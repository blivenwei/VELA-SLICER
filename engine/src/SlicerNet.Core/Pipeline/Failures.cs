using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Pipeline;

/// <summary>工作单元键：<c>stageId &lt;&lt; 40 | (rank + 1)</c>，整数序即（阶段，Z_top，r，i）序。低 40 位为 0 表示阶段级或阶段前置，为 2^40 − 1 表示阶段尾部。</summary>
public static class UnitKey
{
    private const int RankBits = 40;
    private const long LowMask = (1L << RankBits) - 1;

    /// <summary>可编码的最大合并序（不含）：rank + 1 必须小于尾部值 2^40 − 1。</summary>
    public const long MaxRank = LowMask - 1;

    /// <summary>阶段 ID 上限（不含）：stageId &lt;&lt; 40 须留在 long 正半轴内。</summary>
    public const int MaxStageId = 1 << 23;

    public static long Of(int stageId, int rank)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stageId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(stageId, MaxStageId);
        ArgumentOutOfRangeException.ThrowIfNegative(rank);
        return ((long)stageId << RankBits) | ((long)rank + 1);
    }

    /// <summary>阶段级（或阶段前置，如 P3 规划）失败的键，小于本阶段任何单元键。</summary>
    public static long StageLevel(int stageId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stageId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(stageId, MaxStageId);
        return (long)stageId << RankBits;
    }

    /// <summary>阶段尾部（如 P8 文件尾）的键，大于本阶段任何单元键。</summary>
    public static long StageTail(int stageId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stageId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(stageId, MaxStageId);
        return ((long)stageId << RankBits) | LowMask;
    }

    public static int StageOf(long key) => (int)(key >> RankBits);

    /// <summary>单元键的合并序；阶段级与尾部键返回 −1。</summary>
    public static long RankOf(long key)
    {
        long low = key & LowMask;
        return low == 0 || low == LowMask ? -1 : low - 1;
    }
}

/// <summary>"不支持"类失败附带的一条原因。<paramref name="Text"/> 为消息表条目代入参数后的消息；消息号是判定行的 row id，没有判定行的码为消息表中渠道 <c>support_reason</c> 的条目。</summary>
public readonly record struct SupportReason(string Category, string Key, string Value, Messages.MessageText Text)
{
    public string Code => CodeOf(Text.Code);

    /// <summary><c>reasons[].message</c>：<c>"原因码: "</c> 接 <c>message_en</c> 代入参数后的文本。</summary>
    public string Message => Code + ": " + Text.Text;

    /// <summary>
    /// 按消息号建原因。<c>{key}</c>、<c>{value}</c> 由 <paramref name="key"/>、<paramref name="value"/> 代入（即 <c>reasons[].key</c>、<c>reasons[].value</c>），不在 <paramref name="args"/> 中给出；
    /// 其余占位符按名称取自 <paramref name="args"/>，次序不限，须与模板一一对应（<c>gen-support-table.py --check</c> 对字面调用静态核对）。
    /// </summary>
    public static SupportReason Of(string category, string key, string value, string messageId, params Messages.MessageArg[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Messages.MessageEntry e = Messages.MessageTable.Entry(messageId);
        var ordered = new Messages.MessageArg[e.Params.Count];
        int used = 0;
        for (int i = 0; i < ordered.Length; i++)
        {
            string name = e.Params[i];
            if (name is "key" or "value")
            {
                ordered[i] = new Messages.MessageArg(name, name == "key" ? key : value);
                continue;
            }

            int k = Array.FindIndex(args, a => string.Equals(a.Name, name, StringComparison.Ordinal));
            if (k < 0)
            {
                throw new InvalidOperationException("internal error: support reason " + messageId + " needs parameter '" + name + "' (S-MSG-001)");
            }

            ordered[i] = args[k];
            used++;
        }

        if (used != args.Length)
        {
            throw new InvalidOperationException("internal error: support reason " + messageId + " got a parameter its template does not use (S-MSG-001)");
        }

        return new SupportReason(category, key, value, Messages.MessageTable.Text(messageId, ordered));
    }

    /// <summary>消息号中点号之前的部分（<c>&lt;code&gt;</c> 或 <c>&lt;code&gt;.&lt;后缀&gt;</c>）。</summary>
    internal static string CodeOf(string messageId)
    {
        int dot = messageId.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? messageId : messageId[..dot];
    }

    public SafetyHint? Hint { get; init; }

    public bool IsSafetyReject => Hint is not null;
}

/// <summary>失败记录。类别复用 <see cref="GeoErrorCategory"/>（数值冻结）。消息只含输入派生的数据。</summary>
public sealed class FailureRecord
{
    private readonly SupportReason[] _reasons;

    public FailureRecord(
        GeoErrorCategory category,
        Messages.MessageText text,
        long unitKey,
        WarningLocation location,
        IReadOnlyList<SupportReason>? reasons = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        Category = category;
        Text = text;
        ReasonCode = SupportReason.CodeOf(text.Code);
        UnitKey = unitKey;
        Location = location;
        _reasons = reasons is null ? [] : [.. reasons];
    }

    public GeoErrorCategory Category { get; }

    public string ReasonCode { get; }

    public long UnitKey { get; }

    /// <summary>物体、零件、实例；层号在收尾时由单元键换算（D-PIPE-001 2.4）。</summary>
    public WarningLocation Location { get; }

    /// <summary>消息号与参数（<c>report.json</c> 的 <c>errors[].message_id</c>、<c>params</c>）。</summary>
    public Messages.MessageText Text { get; }

    public string Message => Text.Text;

    public ReadOnlySpan<SupportReason> Reasons => _reasons;

    public int ExitCode => Category switch
    {
        GeoErrorCategory.Unsupported => 3,
        GeoErrorCategory.Precondition => 5,
        _ => 70,
    };

    public static FailureRecord FromException(Exception exception, long unitKey, string stageName, WarningLocation location)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(stageName);
        return exception switch
        {
            PipelineFailureException p => new FailureRecord(p.Category, p.Text, unitKey, p.Location ?? location, p.Reasons),
            // 场景校验只能由整体阶段（P2、P5a、P7t、P8）抛出；单元体内抛出是实现缺陷。
            SceneValidationException => new FailureRecord(GeoErrorCategory.Internal, Messages.MessageTable.Text("E-SCENE-IN-UNIT", ("stage", stageName)), unitKey, location),
            // 几何库的诊断码（E-GEO-*、E-VOR-*、E-ORD-*、TRI-*）在表中为 {detail} 条目：几何层不认识消息表，消息原文作参数。
            GeoException g => new FailureRecord(g.Category, Messages.MessageTable.Text(g.Code, ("detail", g.Message)), unitKey, location),
            _ => new FailureRecord(
                GeoErrorCategory.Internal,
                Messages.MessageTable.Text(
                    "E-INTERNAL.exception",
                    ("exception", exception.GetType().Name),
                    ("stage", stageName),
                    ("unit", unitKey.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("detail", exception.Message)),   // 带上异常消息，调用方（C# 软件）能看到原因
                unitKey,
                location),
        };
    }
}

/// <summary>阶段体报告可预期失败的异常。</summary>
/// 只给消息文本的构造为内部错误 <c>E-INTERNAL</c>（消息原文作 <c>{detail}</c>）；其余失败给消息表条目。
public sealed class PipelineFailureException : Exception
{
    private readonly SupportReason[] _reasons = [];

    public PipelineFailureException()
        : this("pipeline failure")
    {
    }

    public PipelineFailureException(string message)
        : this(GeoErrorCategory.Internal, Internal(message))
    {
    }

    public PipelineFailureException(string message, Exception innerException)
        : base(message, innerException)
    {
        Category = GeoErrorCategory.Internal;
        Text = Internal(message);
    }

    public PipelineFailureException(
        GeoErrorCategory category,
        Messages.MessageText text,
        WarningLocation? location = null,
        IReadOnlyList<SupportReason>? reasons = null)
        : base((text ?? throw new ArgumentNullException(nameof(text))).Text)
    {
        Category = category;
        Text = text;
        Location = location;
        _reasons = reasons is null ? [] : [.. reasons];
    }

    public GeoErrorCategory Category { get; }

    /// <summary>消息号与参数；原因码是消息号中点号之前的部分。</summary>
    public Messages.MessageText Text { get; }

    public string ReasonCode => SupportReason.CodeOf(Text.Code);

    public WarningLocation? Location { get; }

    public IReadOnlyList<SupportReason> Reasons => _reasons;

    /// <summary>以一条"不支持"原因结束的运行期失败（<paramref name="code"/> 为 <c>E-SUP-RUNTIME</c>、<c>E-SUP-CONFIG</c> 或 <c>E-SAFETY-REJECT</c>）：消息为
    /// <c>{code}: {reason}</c>（<c>{reason}</c> 出处 <c>support.reasons[0]</c>，不带前缀）。</summary>
    public static PipelineFailureException Unsupported(string code, SupportReason reason, WarningLocation? location = null) =>
        Unsupported(code, [reason], location);

    /// <summary>同上，多条原因时消息取第一条。</summary>
    public static PipelineFailureException Unsupported(string code, IReadOnlyList<SupportReason> reasons, WarningLocation? location = null)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        ArgumentOutOfRangeException.ThrowIfZero(reasons.Count);
        return new(GeoErrorCategory.Unsupported, Messages.MessageTable.Text(code + ".reason", ("code", reasons[0].Code), ("reason", reasons[0].Text.Text)), location, reasons);
    }

    private static Messages.MessageText Internal(string message) => Messages.MessageTable.Text("E-INTERNAL.detail", ("detail", message ?? string.Empty));
}
