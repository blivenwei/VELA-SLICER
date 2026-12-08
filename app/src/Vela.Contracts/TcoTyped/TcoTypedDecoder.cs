using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vela.Contracts.TcoTyped;

public static class TcoTypedDecoder
{
 public const int MaximumJsonBytes = 1024 * 1024, MaximumDepth = 64, MaximumNodes = 131072;
 private static readonly UTF8Encoding StrictUtf8 = new(false, true);
 private static readonly TcoTypedJsonContext Context = CreateContext();
 private static TcoTypedJsonContext CreateContext()
 {
  var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = false };
  options.Converters.Add(new TcoWireInt64Converter());
  options.Converters.Add(new TcoTimeRowConverter());
  return new(options);
 }
 // Only these six published report contracts are implemented; no caller-provided schema/type is accepted.
 public static KernelResult<T> Decode<T>(ReadOnlyMemory<byte> json) where T : class
 {
  if (typeof(T) != typeof(TcoPrintSummaryDto) && typeof(T) != typeof(TcoToolchangeEventsDto)
   && typeof(T) != typeof(TcoTimeBreakdownDto) && typeof(T) != typeof(TcoHeaterPlanDto)
   && typeof(T) != typeof(TcoPurgePlanDto) && typeof(T) != typeof(TcoRegionExposureDto))
   return new(ErrorCode.Unsupported, null, "Only the six published report DTOs are implemented by this candidate.");
  if (json.IsEmpty || json.Length > MaximumJsonBytes) return new(ErrorCode.InvalidArgument, null, "Typed report byte budget exceeded.");
  try
  {
   // Caller memory is not immutable: validate and deserialize one private image.
   var snapshot = json.ToArray();
   _ = StrictUtf8.GetCharCount(snapshot);
   using var document = JsonDocument.Parse(snapshot, new JsonDocumentOptions { MaxDepth = MaximumDepth });
   int nodes = 0; CheckDocument(document.RootElement, ref nodes);
   var schema = TcoPublishedSchemaCatalog.For(typeof(T))!.Value;
   Validate(document.RootElement, schema, schema);
   var metadata = (JsonTypeInfo<T>)Context.GetTypeInfo(typeof(T))!;
   var value = JsonSerializer.Deserialize(snapshot.AsSpan(), metadata);
   return value is null ? new(ErrorCode.ProtocolMismatch, null, "Typed report is null.") : new(ErrorCode.Success, value);
  }
  catch (TcoRepresentationException ex) { return new(ErrorCode.Unsupported, null, ex.Message); }
  catch (Exception ex) when (ex is JsonException or DecoderFallbackException or EncoderFallbackException or InvalidOperationException)
  { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
 }
 private static void CheckDocument(JsonElement value, ref int nodes)
 {
  if (++nodes > MaximumNodes) throw new TcoRepresentationException("Typed report node budget exceeded.");
  if (value.ValueKind == JsonValueKind.Object)
  {
   var names = new HashSet<string>(StringComparer.Ordinal);
   foreach (var property in value.EnumerateObject())
   {
    if (!names.Add(property.Name)) throw new JsonException("Duplicate report property: " + property.Name);
    _ = StrictUtf8.GetByteCount(property.Name); CheckDocument(property.Value, ref nodes);
   }
  }
  else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) CheckDocument(item, ref nodes);
  else if (value.ValueKind == JsonValueKind.String) _ = StrictUtf8.GetByteCount(value.GetString()!);
  else if (value.ValueKind == JsonValueKind.Number && (!value.TryGetDouble(out var number) || !double.IsFinite(number)))
   throw new JsonException("Nonfinite report number.");
 }
 private static bool MatchesType(JsonElement value, string? type) => type switch
 {
  "object" => value.ValueKind == JsonValueKind.Object, "array" => value.ValueKind == JsonValueKind.Array,
  "string" => value.ValueKind == JsonValueKind.String, "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
  "null" => value.ValueKind == JsonValueKind.Null, "number" => value.ValueKind == JsonValueKind.Number,
  "integer" => value.ValueKind == JsonValueKind.Number && TcoWireInteger.IsInteger(value.GetRawText()),
  _ => throw new TcoRepresentationException("Unsupported published schema type.")
 };
 private static void Require(bool condition, string why) { if (!condition) throw new JsonException(why); }
 private static void Validate(JsonElement value, JsonElement schema, JsonElement root)
 {
  if (schema.TryGetProperty("$ref", out var reference))
  {
   var path = reference.GetString()!;
   if (!path.StartsWith("#/$defs/", StringComparison.Ordinal)) throw new TcoRepresentationException("Only local published $defs are supported.");
   Validate(value, root.GetProperty("$defs").GetProperty(path[8..]), root);
  }
  if (schema.TryGetProperty("oneOf", out var alternatives))
  {
   int matched = 0;
   foreach (var alternative in alternatives.EnumerateArray())
   { try { Validate(value, alternative, root); matched++; } catch (JsonException) { } }
   Require(matched == 1, "Published oneOf does not match exactly once.");
  }
  if (schema.TryGetProperty("type", out var type))
   Require(type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(t => MatchesType(value, t.GetString())) : MatchesType(value, type.GetString()), "Wrong report field type.");
  if (schema.TryGetProperty("const", out var constant)) Require(value.ValueKind == constant.ValueKind && (value.ValueKind == JsonValueKind.String ? value.GetString() == constant.GetString() : value.GetRawText() == constant.GetRawText()), "Wrong report schema/version.");
  if (schema.TryGetProperty("enum", out var values))
   Require(values.EnumerateArray().Any(e => e.ValueKind == value.ValueKind && (e.ValueKind == JsonValueKind.String ? e.GetString() == value.GetString() : e.GetRawText() == value.GetRawText())), "Unknown report enum value.");
  if (value.ValueKind == JsonValueKind.Number)
  {
   if (schema.TryGetProperty("minimum", out var min))
    Require(ComparePublishedBoundary(value.GetRawText(), min) >= 0, "Report number below published minimum.");
   if (schema.TryGetProperty("maximum", out var max)) Require(ComparePublishedBoundary(value.GetRawText(), max) <= 0, "Report number above published maximum.");
  }
  if (value.ValueKind == JsonValueKind.Object)
  {
   if (schema.TryGetProperty("required", out var required)) foreach (var name in required.EnumerateArray()) Require(value.TryGetProperty(name.GetString()!, out _), "Missing required report field: " + name.GetString());
   bool hasProperties = schema.TryGetProperty("properties", out var properties);
   foreach (var property in value.EnumerateObject())
   {
    if (hasProperties && properties.TryGetProperty(property.Name, out var definition)) Validate(property.Value, definition, root);
    else if (schema.TryGetProperty("additionalProperties", out var additional))
    { if (additional.ValueKind == JsonValueKind.False) throw new JsonException("Unknown report property."); if (additional.ValueKind == JsonValueKind.Object) Validate(property.Value, additional, root); }
    // Published default allows unknown fields; the DTO intentionally ignores them.
   }
  }
  if (value.ValueKind == JsonValueKind.Array)
  {
   int count = value.GetArrayLength();
   if (schema.TryGetProperty("minItems", out var min)) Require(count >= min.GetInt32(), "Report array too short.");
   if (schema.TryGetProperty("maxItems", out var max)) Require(count <= max.GetInt32(), "Report array too long.");
   var prefix = schema.TryGetProperty("prefixItems", out var prefixValue) ? prefixValue.EnumerateArray().ToArray() : [];
   bool hasItems = schema.TryGetProperty("items", out var items); int index = 0;
   foreach (var item in value.EnumerateArray())
   {
    if (index < prefix.Length) Validate(item, prefix[index], root);
    else if (hasItems) { if (items.ValueKind == JsonValueKind.False) throw new JsonException("Unexpected tuple element."); if (items.ValueKind == JsonValueKind.Object) Validate(item, items, root); }
    index++;
   }
  }
 }
 // All bounds in these six pinned schemas are exactly 0 or 1. Compare the decimal token before conversion to double: 1+epsilon
 // must not become 1, and a negative nonzero underflow must not become a valid zero.
 private static int ComparePublishedBoundary(string raw, JsonElement boundary)
 {
  int bound = boundary.GetInt32();
  if (bound is not (0 or 1)) throw new TcoRepresentationException("Unsupported published numeric boundary.");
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
  // Saturate by sign before adding the small mantissa length, avoiding overflow.
  if (exponent > MaximumJsonBytes) return 1;
  if (exponent < -MaximumJsonBytes) return -1;
  long decimalPlaces = digits.Length + exponent - fractions;
  if (decimalPlaces != 1) return decimalPlaces < 1 ? -1 : 1;
  return digits[0] == '1' && digits.AsSpan(1).IndexOfAnyExcept('0') < 0 ? 0 : 1;
 }
}
internal sealed class TcoRepresentationException(string message) : Exception(message);
internal static class TcoWireInteger
{
 // Exact decimal-token classification, without binary-double rounding. Host range rejection is separately Unsupported.
 private static (string Digits, int Scale, bool Negative) Parts(string raw)
 {
  if (raw.Length > 256) throw new TcoRepresentationException("Integer token exceeds host budget.");
  int e = raw.IndexOfAny(['e', 'E']); var mantissa = e < 0 ? raw : raw[..e]; int exponent = 0;
  if (e >= 0 && (!int.TryParse(raw[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || exponent is < -10000 or > 10000)) throw new TcoRepresentationException("Integer exponent exceeds host budget.");
  bool negative = mantissa[0] == '-'; if (negative) mantissa = mantissa[1..];
  int dot = mantissa.IndexOf('.'); int fractions = dot < 0 ? 0 : mantissa.Length - dot - 1;
  return (mantissa.Replace(".", "", StringComparison.Ordinal), exponent - fractions, negative);
 }
 internal static bool IsInteger(string raw)
 {
  var p = Parts(raw); if (p.Digits.All(c => c == '0') || p.Scale >= 0) return true;
  int remove = -p.Scale; return remove <= p.Digits.Length && p.Digits.AsSpan(p.Digits.Length - remove).IndexOfAnyExcept('0') < 0;
 }
 internal static long Read(string raw)
 {
  if (!IsInteger(raw)) throw new JsonException("Noninteger report value.");
  var p = Parts(raw); if (p.Digits.All(c => c == '0')) return 0;
  string digits = (p.Scale < 0 ? p.Digits[..(p.Digits.Length + p.Scale)] : p.Digits).TrimStart('0');
  if (digits.Length + Math.Max(p.Scale, 0) > 19) throw new TcoRepresentationException("Integer exceeds Int64 host representation.");
  digits += new string('0', Math.Max(p.Scale, 0));
  if (!long.TryParse((p.Negative ? "-" : "") + digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)) throw new TcoRepresentationException("Integer exceeds Int64 host representation.");
  return value;
 }
}
internal sealed class TcoWireInt64Converter : JsonConverter<long>
{
 public override long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
 { using var document = JsonDocument.ParseValue(ref reader); if (document.RootElement.ValueKind != JsonValueKind.Number) throw new JsonException("Integer required."); return TcoWireInteger.Read(document.RootElement.GetRawText()); }
 public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}
internal sealed class TcoTimeRowConverter : JsonConverter<TcoTypedTimeRow>
{
 public override TcoTypedTimeRow Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
 {
  using var document = JsonDocument.ParseValue(ref reader); var row = document.RootElement;
  if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 4) throw new JsonException("Four-column time row required.");
  return new(row[0].GetDouble(), TcoWireInteger.Read(row[1].GetRawText()), TcoWireInteger.Read(row[2].GetRawText()), TcoWireInteger.Read(row[3].GetRawText()));
 }
 public override void Write(Utf8JsonWriter writer, TcoTypedTimeRow value, JsonSerializerOptions options)
 { writer.WriteStartArray(); writer.WriteNumberValue(value.ModelTimeSeconds); writer.WriteNumberValue(value.ByteOffset); writer.WriteNumberValue(value.Layer); writer.WriteNumberValue(value.ToolchangeIndex); writer.WriteEndArray(); }
}
