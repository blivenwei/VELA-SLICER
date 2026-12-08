using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vela.Contracts.TcoMachineContractCandidate;
[JsonSourceGenerationOptions(GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TcoCalibrationDto))]
[JsonSerializable(typeof(TcoValidationDto))]
internal sealed partial class TcoMachineJsonContext : JsonSerializerContext;
