using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Contracts.TcoHeaderCandidate;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TcoHeaderWire))]
internal partial class TcoHeaderJsonContext : JsonSerializerContext { }

internal sealed class TcoHeaderIntegerConverter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return TcoHeaderDecoder.Integer(document.RootElement);
    }
    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}
