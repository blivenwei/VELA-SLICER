using Vela.Contracts;
namespace Vela.Application.Preview;

/// <summary>The toolhead collision state of a slice as the preview player shows it.</summary>
public enum ToolheadCollisionStatus { NotChecked, None, Found }

/// <summary>Reads the toolhead collision report SliceCore wrote while slicing (slice reply "collisionPath"), the <c>tco.collision/1</c>
/// document. The report feeds the preview player only; blocking printing is decided by the slice's warnings (X-COLLIDE.* with
/// blocksPrint), never by this report.</summary>
public static class ToolheadCollisionCheck
{
    public static string? PathFromSliceReply(System.Text.Json.JsonElement? data) =>
        data is { ValueKind: System.Text.Json.JsonValueKind.Object } root && root.TryGetProperty("collisionPath", out var path)
        && path.ValueKind == System.Text.Json.JsonValueKind.String && path.GetString() is { Length: > 0 } value ? value : null;

    public static KernelResult<CollisionReport> Read(string? path)
    {
        if (path is null) return new(ErrorCode.Unsupported, null, "The slice has no toolhead collision report.");
        if (!Path.IsPathFullyQualified(path)) return new(ErrorCode.InvalidArgument, null, "The collision report path is not absolute.");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new(ErrorCode.IoError, null, "The collision report is missing.");
            // tco.collision/1 lists at most 500 events; anything far larger is not such a report.
            if (info.Length > MaximumBytes) return new(ErrorCode.ProtocolMismatch, null, "The collision report is too large.");
            return new(ErrorCode.Success, CollisionReport.Parse(File.ReadAllBytes(path)));
        }
        // Parse wraps its failures in InvalidDataException; the others are a safety net so a corrupt report never
        // escapes into the slice publish (it is "not checked" instead).
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or OverflowException or FormatException
            or KeyNotFoundException or InvalidOperationException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        { return new(ErrorCode.IoError, null, ex.Message); }
    }

    /// <summary>What the player says about a slice's report: no report is "not checked", never "no collisions".</summary>
    public static ToolheadCollisionStatus StatusOf(CollisionReport? report) =>
        report is null ? ToolheadCollisionStatus.NotChecked : report.Hits > 0 ? ToolheadCollisionStatus.Found : ToolheadCollisionStatus.None;

    /// <summary>Upper bound on a report file (500 events of a few hundred bytes each, with a wide margin).</summary>
    public const long MaximumBytes = 16L * 1024 * 1024;
}
