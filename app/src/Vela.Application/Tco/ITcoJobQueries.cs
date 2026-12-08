using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using Vela.Contracts.Tco;

namespace Vela.Application.Tco;

/// <summary>Identity of one retained native job at one export.</summary>
public sealed record TcoJobKey(Guid SessionId, Guid JobId, ulong InputEpoch, ulong SliceEpoch);

/// <summary>One tco_get_json answer; <see cref="Json"/> is the raw UTF-8 object when TcoStatus is TCO_OK.</summary>
public sealed record TcoQueryAnswer(string Query, string TcoStatus, ReadOnlyMemory<byte> Json, string? Message = null)
{
    public bool IsOk => TcoStatus == "TCO_OK";
}

/// <summary>Fetches results of the retained job of the current slice. The Worker owns the job;
/// the Application only names it by (jobId, epochs).</summary>
public interface ITcoJobQueries
{
    Task<KernelResult<ImmutableArray<TcoQueryAnswer>>> QueryAsync(TcoJobKey job, IReadOnlyList<string> queries, CancellationToken cancellationToken);
    Task<KernelResult<ImmutableArray<TcoTimeRow>>> GetTimeTableAsync(TcoJobKey job, CancellationToken cancellationToken);
    /// <summary>Idempotent: an unknown or already released job is Success.</summary>
    Task<KernelResult> ReleaseAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken);
}

public static class TcoJobCommands
{
    public const string Query = TcoJobProtocol.Query;
    public const string TimeTable = TcoJobProtocol.TimeTable;
    public const string Release = TcoJobProtocol.Release;
    public const int MaximumTimeTableRows = 65536;
}

internal sealed class WorkerTcoJobQueries(Func<WorkerClient> currentWorker) : ITcoJobQueries
{
    // Resolved per call: Worker recovery switches the session's Worker; old job keys then fail on the new one.
    private WorkerClient worker => currentWorker();

    public async Task<KernelResult<ImmutableArray<TcoQueryAnswer>>> QueryAsync(TcoJobKey job, IReadOnlyList<string> queries, CancellationToken ct)
    {
        if (job is null || job.JobId == Guid.Empty || queries is null || queries.Count == 0 || queries.Any(string.IsNullOrWhiteSpace))
            return new(ErrorCode.InvalidArgument, default);
        var id = Guid.NewGuid();
        var response = await worker.RequestNativeAsync(TcoJobCommands.Query,
            new TcoJobQueryRequest(job.SessionId, job.JobId, job.InputEpoch, job.SliceEpoch, queries.ToArray()), id, ct).ConfigureAwait(false);
        if (response.RequestId != id || !Enum.IsDefined(response.ErrorCode)) return new(ErrorCode.ProtocolMismatch, default, "tco-job-query response identity differs.");
        if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, default, response.Message);
        try
        {
            var data = response.Data ?? throw new JsonException("tco-job-query payload is missing.");
            CheckEcho(data, job);
            var results = data.GetProperty("results");
            if (results.GetArrayLength() != queries.Count) throw new JsonException("tco-job-query answered a different number of queries.");
            var answers = ImmutableArray.CreateBuilder<TcoQueryAnswer>(queries.Count);
            int index = 0;
            foreach (var item in results.EnumerateArray())
            {
                string query = item.GetProperty("query").GetString()!;
                if (query != queries[index++]) throw new JsonException("tco-job-query answers are out of order.");
                string status = item.GetProperty("tcoStatus").GetString()!;
                ReadOnlyMemory<byte> json = default;
                if (status == "TCO_OK")
                {
                    var body = item.GetProperty("json");
                    if (body.ValueKind != JsonValueKind.Object) throw new JsonException("TCO_OK answer without a JSON object.");
                    if (TcoQueryNames.SchemaFor(query) is { } schema && (!body.TryGetProperty("schema", out var s) || s.GetString() != schema))
                        throw new JsonException($"{query} answered with another schema.");
                    json = Encoding.UTF8.GetBytes(body.GetRawText());
                }
                string? message = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                answers.Add(new(query, status, json, message));
            }
            return new(ErrorCode.Success, answers.MoveToImmutable());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, default, ex.Message); }
    }

    public async Task<KernelResult<ImmutableArray<TcoTimeRow>>> GetTimeTableAsync(TcoJobKey job, CancellationToken ct)
    {
        if (job is null || job.JobId == Guid.Empty) return new(ErrorCode.InvalidArgument, default);
        var id = Guid.NewGuid();
        var response = await worker.RequestNativeAsync(TcoJobCommands.TimeTable,
            new TcoJobTimeTableRequest(job.SessionId, job.JobId, job.InputEpoch, job.SliceEpoch), id, ct).ConfigureAwait(false);
        if (response.RequestId != id || !Enum.IsDefined(response.ErrorCode)) return new(ErrorCode.ProtocolMismatch, default, "tco-job-time-table response identity differs.");
        if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, default, response.Message);
        try
        {
            var data = response.Data ?? throw new JsonException("tco-job-time-table payload is missing.");
            CheckEcho(data, job);
            var rows = data.GetProperty("rows");
            if (rows.GetArrayLength() > TcoJobCommands.MaximumTimeTableRows) return new(ErrorCode.Unsupported, default, "Time table exceeds the row budget.");
            var builder = ImmutableArray.CreateBuilder<TcoTimeRow>(rows.GetArrayLength());
            foreach (var row in rows.EnumerateArray())
            {
                if (row.GetArrayLength() != 4) throw new JsonException("Time row must have four columns.");
                builder.Add(new(row[0].GetDouble(), row[1].GetInt64(), row[2].GetInt64(), row[3].GetInt64()));
            }
            var table = builder.MoveToImmutable();
            var check = TimeTable.Validate(table);
            return check.IsSuccess ? new(ErrorCode.Success, table) : new(check.ErrorCode, default, check.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, default, ex.Message); }
    }

    public async Task<KernelResult> ReleaseAsync(Guid sessionId, Guid jobId, CancellationToken ct)
    {
        if (jobId == Guid.Empty) return new(ErrorCode.Success);
        var id = Guid.NewGuid();
        var response = await worker.RequestNativeAsync(TcoJobCommands.Release, new TcoJobReleaseRequest(sessionId, jobId), id, ct).ConfigureAwait(false);
        if (response.RequestId != id || !Enum.IsDefined(response.ErrorCode)) return new(ErrorCode.ProtocolMismatch, "tco-job-release response identity differs.");
        return new(response.ErrorCode, response.Message);
    }

    private static void CheckEcho(JsonElement data, TcoJobKey job)
    {
        if (data.GetProperty("jobId").GetGuid() != job.JobId || data.GetProperty("inputEpoch").GetUInt64() != job.InputEpoch
            || data.GetProperty("sliceEpoch").GetUInt64() != job.SliceEpoch)
            throw new JsonException("The Worker answered for another job or epoch.");
    }
}
