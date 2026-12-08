using System.Text.Json.Serialization;
namespace Vela.Contracts.TcoTyped;
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TcoPrintSummaryDto))]
[JsonSerializable(typeof(TcoToolchangeEventsDto))]
[JsonSerializable(typeof(TcoTimeBreakdownDto))]
[JsonSerializable(typeof(TcoHeaterPlanDto))]
[JsonSerializable(typeof(TcoPurgePlanDto))]
[JsonSerializable(typeof(TcoRegionExposureDto))]
internal sealed partial class TcoTypedJsonContext : JsonSerializerContext;
