namespace Vela.Contracts;
/// <summary>Worker-issued internal output reservation; never authorizes user publication.</summary>
public sealed record WorkerOutputReservation(Guid WorkerGeneration, Guid RequestJobId, string GcodePath, string PreviewPath);
public sealed record WorkerReserveSliceOutputInput(Guid RequestJobId);
