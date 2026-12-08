namespace Vela.Contracts;

/// <summary>Fill bed with copies. SliceCore "fill-bed-plan" {object, instance, plate, spacing, rotation, alignToYAxis[, sessionId,
/// authorityId, expectedNativeRevision]} is read-only: it reports progress "fill-bed" {percent} and answers {fillBed: {path ("grid" |
/// "nest" | "none"), requested, copies [{transform (16, row-major, world)}], moved [{object, instance, transform}]}}. The app adds
/// the copies by copy and paste and moves them there (one undo step).</summary>
public static class FillBedProtocol
{
    public const string Command = "fill-bed-plan";
    public const string ProgressMessage = "fill-bed";
}
