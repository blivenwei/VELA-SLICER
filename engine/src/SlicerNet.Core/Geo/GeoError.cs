using System;

namespace SlicerNet.Core.Geo;

/// <summary>
/// GEO 错误类别：与失败记录的四个类别一一对应，是 GEO 全模块（布尔 / 偏置、简化 / 排序 / 索引、
/// 三角剖分、Voronoi / 中轴）唯一的对外错误契约。数值不得改动。
/// </summary>
public enum GeoErrorCategory
{
    /// <summary>请求不在支持范围内（"不支持"，CLI 3）。</summary>
    Unsupported = 1,

    /// <summary>构造中出现的矛盾（"构造不一致"，CLI 70）。</summary>
    ConstructionInconsistency = 2,

    /// <summary>输入或参数不满足前置条件（"前置条件"，CLI 5）。</summary>
    Precondition = 3,

    /// <summary>内部不变式失败，即实现缺陷（"内部错误"，CLI 70）。</summary>
    Internal = 4,
}

/// <summary>GEO 的唯一原因码表。字符串值是契约的一部分，不得改动；新增原因码只在本文件登记，并在 <see cref="CategoryOf"/> 中给出唯一类别。所有模块的内部不变式失败共用 <see cref="Internal"/>，模块名写在消息中。</summary>
public static class GeoErrorCode
{
    // —— 共用 ——

    /// <summary>内部不变式失败（全部 GEO 模块共用）。</summary>
    public const string Internal = "E-GEO-INTERNAL";

    /// <summary>输入坐标不在 |x|,|y| &lt; 2^31 内。</summary>
    public const string Domain = "E-GEO-DOMAIN";

    /// <summary>参数越界（miter 限制、圆弧容差、简化容差、最小面积、半径、上限等）。</summary>
    public const string Parameter = "E-GEO-PARAM";

    public const string OutputDomain = "E-GEO-OUTPUT-DOMAIN";

    public const string OffsetRange = "E-GEO-OFFSET-RANGE";

    public const string OpenDelta = "E-GEO-OPEN-DELTA";

    /// <summary>
    /// 原生 Clipper2 库 snclipper 不可用（缺库、缺导出、架构不符或版本不符），而未显式选托管实现。
    /// 属安装 / 环境问题，类别前置条件（CLI 退出码 5）。
    /// </summary>
    public const string NativeUnavailable = "E-GEO-NATIVE";

    public const string OrderLimit = "E-ORD-LIMIT";

    /// <summary>
    /// 输入几何或输入结构不满足前置条件：路径 / 索引对象序号为负或重复、
    /// 入口候选集非法、顶点数不足；简化输入非规范形式、相邻重复、元素之间交叉。
    /// </summary>
    public const string Input = "E-GEO-INPUT";

    public const string Tri01 = "TRI-01";
    public const string Tri02 = "TRI-02";
    public const string Tri03 = "TRI-03";
    public const string Tri04 = "TRI-04";
    public const string Tri05 = "TRI-05";
    public const string Tri06 = "TRI-06";
    public const string Tri07 = "TRI-07";
    public const string Tri08 = "TRI-08";

    public const string VorDomain = "E-VOR-DOMAIN";
    public const string VorDuplicate = "E-VOR-DUPLICATE";
    public const string VorFewVertices = "E-VOR-FEW-VERTICES";
    public const string VorSelfIntersect = "E-VOR-SELF-INTERSECT";
    public const string VorVertexOnEdge = "E-VOR-VERTEX-ON-EDGE";
    public const string VorNesting = "E-VOR-NESTING";
    public const string VorParam = "E-VOR-PARAM";
    public const string VorInconsistent = "E-VOR-INCONSISTENT";

    /// <summary>原因码的唯一类别（不随调用点变化）。未登记的代码是实现缺陷，抛 <see cref="ArgumentOutOfRangeException"/>。</summary>
    public static GeoErrorCategory CategoryOf(string code) => code switch
    {
        Internal => GeoErrorCategory.Internal,
        VorInconsistent => GeoErrorCategory.ConstructionInconsistency,
        Domain or Parameter or OutputDomain or OffsetRange or OpenDelta or OrderLimit or Input or NativeUnavailable
            or Tri01 or Tri02 or Tri03 or Tri04 or Tri05 or Tri06 or Tri07 or Tri08
            or VorDomain or VorDuplicate or VorFewVertices or VorSelfIntersect or VorVertexOnEdge or VorNesting or VorParam
            => GeoErrorCategory.Precondition,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "unregistered GEO reason code"),
    };
}

/// <summary>
/// GEO 的唯一对外异常。规格定义的失败可以经结果值返回，也可以抛本异常，原因码都取自 <see cref="GeoErrorCode"/>。调用方违约（null、长度不符等编程错误）用 <see cref="ArgumentException"/>，不属于本契约。
/// 消息只含输入派生的数据，不含线程 ID、时间、地址与堆栈；同一输入在任何线程数下类别、原因码与消息相同。
/// </summary>
public sealed class GeoException : Exception
{
    private readonly byte[]? repro;

    public GeoException()
        : this(GeoErrorCode.Internal, GeoErrorCode.Internal)
    {
    }

    public GeoException(string message)
        : this(GeoErrorCode.Internal, message)
    {
    }

    public GeoException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = GeoErrorCode.Internal;
        Category = GeoErrorCategory.Internal;
    }

    /// <summary>以登记的原因码构造；<paramref name="repro"/> 只用于内部错误（复现数据，格式由各模块设计说明定义）。</summary>
    public GeoException(string code, string message, byte[]? repro = null)
        : base(message)
    {
        Code = code;
        Category = GeoErrorCode.CategoryOf(code);
        this.repro = repro;
    }

    public GeoErrorCategory Category { get; }

    /// <summary>稳定原因码（<see cref="GeoErrorCode"/>）。</summary>
    public string Code { get; }

    /// <summary>复现数据（只有内部错误可能携带）。</summary>
    public ReadOnlySpan<byte> ReproBytes => repro;
}
