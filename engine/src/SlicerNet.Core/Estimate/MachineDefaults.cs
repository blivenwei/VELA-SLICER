namespace SlicerNet.Core.Estimate;

/// <summary>内置缺省标定值，目前只用这一套（给出标定表文件即判不支持）。每个量的来源写在注释中，<c>estimate.json</c> 的 <c>calibration.values_used</c> 按这里写出。</summary>
internal static class MachineDefaults
{
    /// <summary>最大速度 mm/s（firmware_doc）。</summary>
    public const double MaxVelocity = 500;

    /// <summary>最大加速度 mm/s²；文件中尚未设定加速度时的当前值。</summary>
    public const double MaxAccel = 20000;

    /// <summary><c>square_corner_velocity</c> mm/s。</summary>
    public const double SquareCornerVelocity = 8;

    /// <summary><c>minimum_cruise_ratio</c>（临时取值，default）。</summary>
    public const double MinimumCruiseRatio = 0.5;

    /// <summary>纯挤出速度 mm/s 与加速度 mm/s²。</summary>
    public const double ExtrudeOnlyVelocity = 100;

    public const double ExtrudeOnlyAccel = 5000;

    /// <summary>挤出头瞬时拐角速度 ICV mm/s。</summary>
    public const double InstantaneousCornerVelocity = 1;

    /// <summary>Z 最大速度 mm/s 与加速度 mm/s²。</summary>
    public const double MaxZVelocity = 30;

    public const double MaxZAccel = 500;

    /// <summary>圆弧分段长度 mm（firmware_doc）。</summary>
    public const double ArcResolutionMm = 1;

    /// <summary>S7 内置 v0 的圆弧分段长度 mm〔源码 TimeModel.hpp arc_resolution〕。</summary>
    public const double V0ArcResolutionMm = 0.5;

    /// <summary>换刀后工具头的 Y。</summary>
    public const double ToolchangeParkY = 250;

    /// <summary>物理头 0–3 停靠座的 X（measured v0）。按物理头号索引；超出时停靠座未知。</summary>
    public static readonly double[] DockX = [35.0, 102.7, 170.2, 237.7];

    /// <summary><see cref="DockX"/> 与 <see cref="ToolchangeParkY"/> 的十进制原文（坐标比较用精确值，不经 binary64）。</summary>
    public static readonly string[] DockXText = ["35.0", "102.7", "170.2", "237.7"];

    public const string ToolchangeParkYText = "250";
}
