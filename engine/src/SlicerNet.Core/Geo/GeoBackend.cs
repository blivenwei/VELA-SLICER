using System;

namespace SlicerNet.Core.Geo;

public enum GeoBackend
{
    Library = 0,
    Exact = 1,
}

/// <summary>
/// 后端选择：进程内首次使用时读一次，之后不变。来源（任一为真即用 <see cref="GeoBackend.Exact"/>）：AppContext 开关 <c>SlicerNet.Geo.ExactPipeline</c>，或环境变量
/// <c>SLICERNET_GEO_BACKEND=exact</c>。
/// </summary>
public static class GeoBackendSelection
{
    public const string SwitchName = "SlicerNet.Geo.ExactPipeline";

    public const string EnvironmentVariable = "SLICERNET_GEO_BACKEND";

    /// <summary>当前后端。测试取生产缺省；精确管线的专项测试在其集合夹具里切到 <see cref="GeoBackend.Exact"/>。</summary>
    public static GeoBackend Current { get; internal set; } = Read();

    internal static bool IsLibrary => Current == GeoBackend.Library;

    /// <summary>
    /// 缺省原生而原生 Clipper2 库不可用：不退回托管，两个后端的 Clipper2 运算都会报
    /// <see cref="GeoErrorCode.NativeUnavailable"/>。CLI 在读入输入之前据此以退出码 5 结束。显式托管（<c>SLICERNET_GEO_NATIVE=0</c>）时恒为假。
    /// </summary>
    public static bool NativeLoadFailed => Region.Clipper.NativeClipper.LoadFailed;

    /// <summary>
    /// 缺省原生而原生 Clipper2 库不可用时的错误（原因码 <see cref="GeoErrorCode.NativeUnavailable"/>，类别前置条件）；可用或显式托管时为 null。
    /// </summary>
    public static GeoException? NativeLoadError =>
        Region.Clipper.NativeClipper.LoadFailed ? Region.Clipper.NativeClipper.Unavailable(Region.Clipper.NativeClipper.Failure!) : null;

    /// <summary>
    /// 原生 Clipper1 部分未能用上的提示（写入 <c>report.json</c> 与 <c>build_info.json</c> 的 <c>geo_native</c>，不改退出码）：<c>clipper1_unavailable</c> 表示
    /// Clipper2 原生可用，而垫片的 Clipper1 部分缺失或版本不符，
    /// 有机树的 Clipper1 兼容通道退回托管。其余情形为 null。同一构建在同一台机器上恒定，不影响确定性。
    /// </summary>
    public static string? NativeNotice => Region.Clipper.NativeClipper1.LoadFailed ? "clipper1_unavailable" : null;

    /// <summary>显式选了托管 Clipper2（<c>SLICERNET_GEO_NATIVE=0</c> 或 AppContext <c>SlicerNet.Geo.Native=false</c>）时为 <c>managed</c>，写入
    /// <c>report.json</c> 与 <c>build_info.json</c> 的 <c>geo_clipper2</c>（提示，不改退出码）。</summary>
    public static string? Clipper2Notice => Region.Clipper.NativeClipper.ManagedSelected ? "managed" : null;

    /// <summary>
    /// PolyClipping 问题 #15 的诊断计数（只计数、报告，不纠正）：本进程库直调孔洞树中与父外轮廓同向的孔节点数。
    /// 写入 <c>build_info.json</c> 的 <c>geo_suspect_holes</c>（大于 0 时；易变文件，不参与比对）。
    /// </summary>
    public static long SuspectHoleCount => Region.Clipper.LibraryBackend.SuspectHoleCount;

    private static GeoBackend Read()
    {
        if (AppContext.TryGetSwitch(SwitchName, out bool exact) && exact)
        {
            return GeoBackend.Exact;
        }

        string? env = Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.Equals(env, "exact", StringComparison.OrdinalIgnoreCase) ? GeoBackend.Exact : GeoBackend.Library;
    }
}
