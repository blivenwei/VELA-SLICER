using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Pipeline;

/// <summary>场景校验的一项（message、optKey、objectName）。<see cref="ObjectOrder"/> 与 <see cref="RuleOrder"/> 只用于排序（不涉及物体的项 ObjectOrder 为 −1，排在最前）。</summary>
public sealed record SceneIssue(int ObjectOrder, int RuleOrder, Messages.MessageText Text, string? OptKey, string? ObjectName)
{
    public string MessageId => SupportReason.CodeOf(Text.Code);

    public string Message => Text.Text;
}

/// <summary>阶段体报告场景校验结果的唯一方式：有错误项时抛出，所在阶段以"前置条件"阶段级失败结束（退出码 5）；只有警告项时改用 <see cref="PipelineRun.AddSceneIssues"/>。</summary>
public sealed class SceneValidationException : Exception
{
    private readonly SceneIssue[] _errors = [];
    private readonly SceneIssue[] _warnings = [];

    public SceneValidationException()
        : base("scene validation failed")
    {
    }

    public SceneValidationException(string message)
        : base(message)
    {
    }

    public SceneValidationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SceneValidationException(IReadOnlyList<SceneIssue> errors, IReadOnlyList<SceneIssue>? warnings = null)
        : base("scene validation failed")
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            throw new ArgumentException("at least one error is required", nameof(errors));
        }

        _errors = [.. errors];
        _warnings = warnings is null ? [] : [.. warnings];
    }

    public IReadOnlyList<SceneIssue> Errors => _errors;

    public IReadOnlyList<SceneIssue> Warnings => _warnings;
}

public sealed class SceneValidationResult
{
    internal SceneValidationResult(IReadOnlyList<SceneIssue> errors, IReadOnlyList<SceneIssue> warnings)
    {
        Errors = Sorted(errors);
        Warnings = Sorted(warnings);
    }

    public bool Ok => Errors.Count == 0;

    public IReadOnlyList<SceneIssue> Errors { get; }

    public IReadOnlyList<SceneIssue> Warnings { get; }

    private static SceneIssue[] Sorted(IReadOnlyList<SceneIssue> items)
    {
        SceneIssue[] a = [.. items];
        StableSort.Sort(a, Comparer<SceneIssue>.Create(static (x, y) =>
        {
            int c = x.ObjectOrder.CompareTo(y.ObjectOrder);
            c = c != 0 ? c : x.RuleOrder.CompareTo(y.RuleOrder);
            return c != 0 ? c : string.CompareOrdinal(x.MessageId, y.MessageId);
        }));
        return a;
    }

    /// <summary>阶段级失败：消息写出排序后的第一个错误项的原因与 optKey，另有错误项时注明其余条数；完整列表仍在校验结果中。</summary>
    /// <summary>失败消息：阶段名，首项的消息与键，多于一项时注明其余项数。</summary>
    internal static FailureRecord Failure(int stageId, string stageName, IReadOnlyList<SceneIssue> errors)
    {
        SceneIssue[] sorted = Sorted(errors);
        SceneIssue? e = sorted.Length > 0 ? sorted[0] : null;
        return new(
            GeoErrorCategory.Precondition,
            Messages.MessageTable.Text(
                "E-SCENE-VALIDATION",
                ("stage", stageName),
                ("issue", e?.Message),
                ("key", string.IsNullOrEmpty(e?.OptKey) ? null : e.OptKey),
                ("more", sorted.Length > 1 ? (sorted.Length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null)),
            UnitKey.StageLevel(stageId),
            default);
    }
}
