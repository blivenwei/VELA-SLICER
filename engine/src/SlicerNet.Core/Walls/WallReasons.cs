using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Walls;

/// <summary>P5 运行时兜底的错误类别与原因码：失败一律为 <see cref="GeoErrorCategory.Unsupported"/> / <see cref="ErrorCode"/>，原因码放在 <c>reasons[]</c> 的 Key 字段。</summary>
public static class WallReasons
{
    /// <summary>"不支持"类运行时错误。</summary>
    public const string ErrorCode = "E-SUP-RUNTIME";

    // 动态兜底项（字节序：OVERHANG < OVERHANG_DETECTION_OFF）。THIN_FEATURE、TOP_ONE_WALL_PARTIAL 已撤，码名只作追溯。
    public const string Overhang = "OVERHANG";

    /// <summary><c>detect_overhang_wall</c> = 0 且墙有悬垂。已撤销（原版照切），码名只作追溯。</summary>
    public const string OverhangDetectionOff = "OVERHANG_DETECTION_OFF";
    /// <summary>已撤：P5 不再产出，只作追溯。</summary>
    public const string ThinFeature = "THIN_FEATURE";
    /// <summary>已撤：P5 不再产出，只作追溯。</summary>
    public const string TopOneWallPartial = "TOP_ONE_WALL_PARTIAL";

    // 配置兜底（正常由 P2 先拦下）。原因码暂定。
    public const string WallGenerator = "WALL_GENERATOR";
    public const string WallLoops = "WALL_LOOPS_OUT_OF_RANGE"; // 0 照原版放行后只兜超出元数据范围
    public const string WallWidth = "WALL_WIDTH";
    public const string WallSequence = "WALL_SEQUENCE";
    public const string WallDirection = "WALL_DIRECTION";
    public const string SeamPosition = "SEAM_POSITION";
    public const string SeamGapNegative = "SEAM_GAP_NEGATIVE";
    public const string ConfigRead = "CONFIG_READ";

    /// <summary><c>reasons[]</c> 的类别字段（暂定）。</summary>
    public const string CategoryDynamic = "dynamic";
    public const string CategoryConfig = "config";

    internal static WarningLocation LocationOf(RegionDescriptor d) =>
        new(d.ObjectIndex, d.Parts[0], d.Instance);

    internal static PipelineFailureException Fail(RegionDescriptor? d, string category, string reason, string key, string value, string message)
    {
        SupportReason r = SupportReason.Of(category, key, value, reason + ".wal", ("problem", message));
        return PipelineFailureException.Unsupported(ErrorCode, r, d is null ? null : LocationOf(d));
    }

    /// <summary>已按判定行建好的原因（如 <c>OVERHANG_DETECTION_OFF</c>）的"不支持"结束。</summary>
    internal static PipelineFailureException Fail(RegionDescriptor? d, SupportReason reason) =>
        PipelineFailureException.Unsupported(ErrorCode, reason, d is null ? null : LocationOf(d));

    internal static string Dec(long v) => v.ToString(CultureInfo.InvariantCulture);

    internal static string Dec(System.Int128 v) => v.ToString(CultureInfo.InvariantCulture);
}
