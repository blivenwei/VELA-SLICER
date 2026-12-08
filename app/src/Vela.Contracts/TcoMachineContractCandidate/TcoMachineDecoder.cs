using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Vela.Contracts.TcoTyped;

namespace Vela.Contracts.TcoMachineContractCandidate;

/// <summary>Owned decoded contract plus the exact private wire image, including unknown open fields and presence.</summary>
public sealed class TcoMachineContractSnapshot<T> where T : class
{
    public T Value { get; }
    public ImmutableArray<byte> OriginalUtf8 { get; }
    public string ContractSourceManifestSha256 => TcoMachineSchemaCatalog.PublisherCoreManifestSha256;
    internal TcoMachineContractSnapshot(T value, byte[] snapshot)
    { Value = value; OriginalUtf8 = ImmutableArray.CreateRange(snapshot); }
}

/// <summary>Fixed calibration/validation contract candidate only; decoding grants no machine or print authority.</summary>
public static class TcoMachineDecoder
{
    public const int MaximumJsonBytes = 1024 * 1024, MaximumDepth = 64, MaximumNodes = 131072;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TcoMachineJsonContext Context = CreateContext();
    private static TcoMachineJsonContext CreateContext()
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = false, MaxDepth = MaximumDepth };
        // Same Contracts assembly internal integer implementation as the six-report candidate; no forked coercion.
        options.Converters.Add(new TcoWireInt64Converter());
        options.Converters.Add(new JsonStringEnumConverter<TcoFirmwareFamily>(allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<TcoFirmwareSpeedTier>(allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<TcoCalibrationSource>(allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<TcoValidationRule>(allowIntegerValues: false));
        return new(options);
    }
    public static KernelResult<TcoMachineContractSnapshot<T>> Decode<T>(ReadOnlyMemory<byte> input) where T : class
    {
        if (typeof(T) != typeof(TcoCalibrationDto) && typeof(T) != typeof(TcoValidationDto))
            return new(ErrorCode.Unsupported, null, "Only pinned calibration and validation DTOs are supported.");
        if (input.IsEmpty || input.Length > MaximumJsonBytes)
            return new(ErrorCode.InvalidArgument, null, "Machine contract byte budget exceeded.");
        try
        {
            byte[] snapshot = input.ToArray();
            _ = StrictUtf8.GetCharCount(snapshot);
            using var document = JsonDocument.Parse(snapshot, new JsonDocumentOptions { MaxDepth = MaximumDepth });
            int nodes = 0; CheckDocument(document.RootElement, ref nodes);
            var schema = TcoMachineSchemaCatalog.For(typeof(T));
            Validate(document.RootElement, schema, schema);
            var metadata = (JsonTypeInfo<T>)Context.GetTypeInfo(typeof(T))!;
            T? value = JsonSerializer.Deserialize(snapshot.AsSpan(), metadata);
            return value is null ? new(ErrorCode.ProtocolMismatch, null, "Null machine document.")
                : new(ErrorCode.Success, new(value, snapshot));
        }
        catch (TcoRepresentationException ex) { return new(ErrorCode.Unsupported, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or EncoderFallbackException or InvalidOperationException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }
    private static void CheckString(string text)
    {
        _ = StrictUtf8.GetByteCount(text);
        if (text.Contains('\0', StringComparison.Ordinal)) throw new JsonException("NUL cannot enter a native machine contract string.");
    }
    private static void CheckDocument(JsonElement value, ref int nodes)
    {
        if (++nodes > MaximumNodes) throw new TcoRepresentationException("Machine contract node budget exceeded.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Duplicate machine property: " + property.Name);
                CheckString(property.Name); CheckDocument(property.Value, ref nodes);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckDocument(item, ref nodes);
        else if (value.ValueKind == JsonValueKind.String) CheckString(value.GetString()!);
        else if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDouble(out double number) || !double.IsFinite(number))
                throw new TcoRepresentationException("Number exceeds finite Double host representation.");
            string raw = value.GetRawText(); int exponent = raw.IndexOfAny(['e', 'E']);
            var mantissa = exponent < 0 ? raw.AsSpan() : raw.AsSpan(0, exponent);
            if (number == 0 && mantissa.IndexOfAnyInRange('1', '9') >= 0)
                throw new TcoRepresentationException("Nonzero number underflows Double host representation.");
        }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new JsonException(message); }
    private static bool Matches(JsonElement value, string? type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object, "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String, "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null, "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && TcoWireInteger.IsInteger(value.GetRawText()),
        _ => throw new TcoRepresentationException("Unimplemented pinned schema type.")
    };
    // Temporary fixed-schema visitor. Public callers cannot supply schema text or a trusted/fake authority flag.
    private static void Validate(JsonElement value, JsonElement schema, JsonElement root)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            string path = reference.GetString()!;
            if (!path.StartsWith("#/$defs/", StringComparison.Ordinal)) throw new TcoRepresentationException("Only pinned local refs are implemented.");
            Validate(value, root.GetProperty("$defs").GetProperty(path[8..]), root);
        }
        if (schema.TryGetProperty("type", out var type))
            Require(type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(t => Matches(value, t.GetString())) : Matches(value, type.GetString()), "Wrong machine field type.");
        if (schema.TryGetProperty("const", out var constant)) Require(value.ValueKind == constant.ValueKind && value.GetString() == constant.GetString(), "Unknown machine schema version.");
        if (schema.TryGetProperty("enum", out var values))
            Require(values.EnumerateArray().Any(e => e.ValueKind == value.ValueKind && e.GetString() == value.GetString()), "Unknown machine enum.");
        if (value.ValueKind == JsonValueKind.Number)
        {
            string raw = value.GetRawText();
            if (schema.TryGetProperty("minimum", out var min)) Require(CompareBoundary(raw, min.GetInt32()) >= 0, "Below published minimum.");
            if (schema.TryGetProperty("maximum", out var max)) Require(CompareBoundary(raw, max.GetInt32()) <= 0, "Above published maximum.");
            if (schema.TryGetProperty("exclusiveMinimum", out var exclusive)) Require(CompareBoundary(raw, exclusive.GetInt32()) > 0, "Below or equal to exclusive published minimum.");
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required)) foreach (var key in required.EnumerateArray())
                Require(value.TryGetProperty(key.GetString()!, out _), "Missing machine field: " + key.GetString());
            bool hasProperties = schema.TryGetProperty("properties", out var properties);
            foreach (var property in value.EnumerateObject())
            {
                if (hasProperties && properties.TryGetProperty(property.Name, out var definition)) Validate(property.Value, definition, root);
                else if (schema.TryGetProperty("additionalProperties", out var additional))
                {
                    Require(additional.ValueKind != JsonValueKind.False, "Unknown closed machine property.");
                    if (additional.ValueKind == JsonValueKind.Object) Validate(property.Value, additional, root);
                }
            }
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            int count = value.GetArrayLength();
            if (schema.TryGetProperty("minItems", out var min)) Require(count >= min.GetInt32(), "Machine array too short.");
            if (schema.TryGetProperty("maxItems", out var max)) Require(count <= max.GetInt32(), "Machine array too long.");
            if (schema.TryGetProperty("items", out var items)) foreach (var item in value.EnumerateArray()) Validate(item, items, root);
        }
    }
    private static int CompareBoundary(string raw, int bound)
    {
        if (bound is not (0 or 1 or 3)) throw new TcoRepresentationException("Unsupported pinned boundary.");
        int e = raw.IndexOfAny(['e', 'E']); string mantissa = e < 0 ? raw : raw[..e];
        bool negative = mantissa[0] == '-'; if (negative) mantissa = mantissa[1..];
        int dot = mantissa.IndexOf('.'); int fractions = dot < 0 ? 0 : mantissa.Length - dot - 1;
        string digits = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (digits.Length == 0) return bound == 0 ? 0 : -1;
        if (negative) return -1;
        if (bound == 0) return 1;
        long exponent = 0;
        if (e >= 0 && !long.TryParse(raw[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            return raw[e + 1] == '-' ? -1 : 1;
        if (exponent > MaximumJsonBytes) return 1;
        if (exponent < -MaximumJsonBytes) return -1;
        long decimalPlaces = digits.Length + exponent - fractions;
        if (decimalPlaces != 1) return decimalPlaces < 1 ? -1 : 1;
        int leading = digits[0] - '0';
        if (leading != bound) return leading < bound ? -1 : 1;
        return digits.AsSpan(1).IndexOfAnyExcept('0') < 0 ? 0 : 1;
    }
}
