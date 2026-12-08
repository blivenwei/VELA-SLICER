using System;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 切片模块的错误类别：与失败记录的四类、<c>GeoErrorCategory</c> 一一对应，数值不得改动。
/// </summary>
public enum SliceErrorCategory
{
    /// <summary>不在支持范围内（CLI 3）。</summary>
    Unsupported = 1,

    /// <summary>构造中出现的矛盾（CLI 70）。</summary>
    ConstructionInconsistency = 2,

    /// <summary>输入或参数不满足前置条件（CLI 5）。</summary>
    Precondition = 3,

    /// <summary>内部不变式失败（CLI 70）。</summary>
    Internal = 4,
}

public static class SliceErrorCode
{
    public const string PlacementSpan = "E-MESH-PLACEMENT-SPAN";

    /// <summary>调用方违约（零件键重复、耗材号 &lt; 1、层高 ≤ 0、实例无可打印零件等）。</summary>
    public const string Input = "E-SLC-INPUT";

    public const string NoPrintable = "E-SLC-NO-PRINTABLE";

    public const string Sunk = "E-SLC-SUNK";

    public const string UnsupportedRole = "E-SLC-UNSUPPORTED-ROLE";

    public const string UnsupportedXyCompensation = "E-SLC-UNSUPPORTED-XY-COMPENSATION";

    /// <summary>`make_overhang_printable` 开启而物体带修饰体 / 逐零件配置组合，或同一实例各组层序不同。</summary>
    public const string UnsupportedConicalOverhang = "E-SLC-UNSUPPORTED-CONICAL-OVERHANG";

    /// <summary>`interlocking_beam` 开启而在实现范围外：外表面避让为 0、涂色、组合、每头层高、层序不同或外墙线宽为 0。</summary>
    public const string UnsupportedInterlocking = "E-SLC-UNSUPPORTED-INTERLOCKING";

    /// <summary>多色涂色的物体带修饰体 / 逐零件配置组合，或同一实例各组层序不同。</summary>
    public const string UnsupportedPaint = "E-SLC-UNSUPPORTED-PAINT";

    /// <summary>`elefant_foot_compensation` &lt; 0，向外补偿。</summary>
    public const string UnsupportedElephantFootOutward = "E-SLC-UNSUPPORTED-EF-OUTWARD";

    /// <summary>Z 抗锯齿照原版中止的情形（实例多于一个、切片面偏移超出层厚）与混色同开。</summary>
    public const string UnsupportedZaa = "E-SLC-UNSUPPORTED-ZAA";

    /// <summary>同一实例的区域组层集合不同（Q32-2 前）。</summary>
    public const string UnsupportedLayerSets = "E-SLC-UNSUPPORTED-LAYER-SETS";

    /// <summary>阶段声明键在视图中缺失、为 nil 或不可解析，不取任何假定值。</summary>
    public const string ConfigMissing = "E-SLC-CONFIG-MISSING";

    public const string BooleanUnavailable = "E-SLC-BOOLEAN-UNAVAILABLE";

    public const string OffsetUnavailable = "E-SLC-OFFSET-UNAVAILABLE";

    /// <summary>内部不变式失败。</summary>
    public const string Internal = "E-SLC-INTERNAL";

    /// <summary>
    /// P4 某块最终区域的几何运算链 k &gt; <c>MultiMaterialRules.GeoOpChainLimit</c>（170），超出容差断言的前提，判不支持。
    /// 类别 <c>model</c>，值为 k 与区域标识；运行时判定，Worker 回退原版，CLI 退出码 3。
    /// </summary>
    public const string GeoOpChainLimit = "GEO_OP_CHAIN_LIMIT";

    public const string PlacementNonFinite = "E-MESH-PLACEMENT-NONFINITE";

    public const string PlacementSingular = "E-MESH-PLACEMENT-SINGULAR";

    public const string PlacementRange = "E-MESH-PLACEMENT-RANGE";

    /// <summary>原因码的唯一类别。未登记的代码是实现缺陷。</summary>
    public static SliceErrorCategory CategoryOf(string code) => code switch
    {
        PlacementSpan or PlacementNonFinite or PlacementSingular or PlacementRange or Input => SliceErrorCategory.Precondition,
        NoPrintable or Sunk or UnsupportedRole or UnsupportedXyCompensation or UnsupportedConicalOverhang or UnsupportedInterlocking or UnsupportedZaa or UnsupportedPaint or UnsupportedElephantFootOutward or UnsupportedLayerSets or ConfigMissing or BooleanUnavailable or OffsetUnavailable or GeoOpChainLimit => SliceErrorCategory.Unsupported,
        Internal => SliceErrorCategory.Internal,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "unregistered SLC reason code"),
    };
}

/// <summary>
/// 切片模块的唯一对外异常。消息只含输入派生的数据；同一输入在任何线程数下类别、代码与消息相同。
/// </summary>
public sealed class SlicingException : Exception
{
    public SlicingException()
        : this(SliceErrorCode.Internal)
    {
    }

    /// <summary>内部错误 <c>E-SLC-INTERNAL</c>，消息原文作 <c>{detail}</c>。</summary>
    public SlicingException(string message)
        : this(Internal(message), null, null, null)
    {
    }

    public SlicingException(string message, Exception innerException)
        : this(Internal(message), null, null, innerException)
    {
    }

    private SlicingException(Messages.MessageText text, string? key, string? value, Exception? innerException)
        : base(text.Text, innerException)
    {
        Text = text;
        Code = Pipeline.SupportReason.CodeOf(text.Code);
        Category = SliceErrorCode.CategoryOf(Code);
        Key = key;
        Value = value;
    }

    /// <summary>按消息表条目（消息号 = 原因码.变体）建异常；原因码取消息号中点号之前的部分。</summary>
    public static SlicingException Of(string messageId, params Messages.MessageArg[] args) =>
        new(Messages.MessageTable.Text(messageId, args), null, null, null);

    /// <summary>同上，带 <c>reasons[]</c> 一项所需的键名与取值（"不支持"类的回退原因）。</summary>
    public static SlicingException Unsupported(string messageId, string key, string value, params Messages.MessageArg[] args) =>
        new(Messages.MessageTable.Text(messageId, args), key, value, null);

    /// <summary>消息号与参数。</summary>
    public Messages.MessageText Text { get; }

    /// <summary>键名或特征名；未给出时为 null。</summary>
    public string? Key { get; }

    public string? Value { get; }

    public string Code { get; }

    public SliceErrorCategory Category { get; }

    private static Messages.MessageText Internal(string message) => Messages.MessageTable.Text(SliceErrorCode.Internal + ".detail", ("detail", message ?? string.Empty));
}

internal static class SlicingFailures
{
    public static Pipeline.PipelineFailureException ToPipeline(SlicingException e)
    {
        var category = (Geo.GeoErrorCategory)(int)e.Category;
        // "不支持"类附带 reasons[]：类别、键名或特征名、值、说明。
        Pipeline.SupportReason[]? reasons = category == Geo.GeoErrorCategory.Unsupported
            ? [new Pipeline.SupportReason(e.Code == SliceErrorCode.GeoOpChainLimit ? "model" : e.Key is null ? "feature" : "config", e.Key ?? e.Code, e.Value ?? string.Empty, e.Text)]
            : null;
        return new Pipeline.PipelineFailureException(category, e.Text, null, reasons);
    }

    public static T Guard<T>(Func<T> body)
    {
        try
        {
            return body();
        }
        catch (SlicingException e)
        {
            throw ToPipeline(e);
        }
    }
}
