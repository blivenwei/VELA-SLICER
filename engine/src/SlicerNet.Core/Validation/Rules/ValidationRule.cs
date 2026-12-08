using System;
using SlicerNet.Core.Validation.Data;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;
using SlicerNet.Core.Validation.FileStructure;

namespace SlicerNet.Core.Validation.Rules;

/// <summary>发现项等级（拦截 / 警告）。</summary>
public enum Severity : byte
{
    /// <summary>拦截（<c>"block"</c>）。</summary>
    Block,

    /// <summary>警告（<c>"warn"</c>）。</summary>
    Warn,
}

public enum ValidationMode : byte
{
    /// <summary><c>full</c>：全部规则。</summary>
    Full,

    /// <summary><c>safety-only</c>：只运行【安全】规则。</summary>
    SafetyOnly,
}

/// <summary>规则类别。</summary>
public enum RuleScope : byte
{
    /// <summary>【安全】：两种模式都运行；只依赖状态机，不依赖文件结构。</summary>
    Safety,

    /// <summary>质量 / 结构类：只在 <see cref="ValidationMode.Full"/> 运行。</summary>
    Quality,
}

/// <summary>
/// 一条发现项。<see cref="Line"/> 为 0 表示文件级。<see cref="Text"/> 为消息表条目代入参数后的英文消息（消息号为规则子项号，
/// 同一子项有几种说法时为 <c>子项号.变体</c>）。
/// </summary>
public readonly record struct Finding(string Rule, Severity Severity, long Line, Messages.MessageText Text)
{
    public string Message => Text.Text;
}

/// <summary>
/// 规则基类。同一行的回调次序：<see cref="OnLine"/>（状态为本行之前）→ 解释 →
/// <see cref="OnMove"/> / <see cref="OnToolChange"/> / <see cref="OnHeater"/>（状态为本行之后，事件带之前的值）。
/// 规则按 <see cref="Id"/> 字节序依次调用。
/// </summary>
public abstract class ValidationRule
{
    /// <summary>规则族编号（如 <c>V-A</c>）；报告中的编号为族编号加条号（如 <c>V-A.1</c>）。</summary>
    public abstract string Id { get; }

    public abstract RuleScope Scope { get; }

    public virtual void OnBegin(RuleContext context)
    {
    }

    public virtual void OnLine(RuleContext context, GcodeLine line)
    {
    }

    public virtual void OnMove(RuleContext context, in MoveEvent move)
    {
    }

    public virtual void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
    }

    public virtual void OnHeater(RuleContext context, in HeaterEvent heater)
    {
    }

    public virtual void OnEnd(RuleContext context)
    {
    }
}

/// <summary>规则可见的上下文。</summary>
public sealed class RuleContext
{
    private readonly Action<Finding> sink;

    internal RuleContext(ValidationMode mode, ValRulesData rules, StructureIndex structure, ConfigValues? config, JobLimits limits, Interpreter interpreter, Action<Finding> sink)
    {
        Mode = mode;
        Limits = limits;
        Rules = rules;
        Structure = structure;
        Config = config;
        Interpreter = interpreter;
        this.sink = sink;
    }

    public ValidationMode Mode { get; }

    /// <summary>数据文件（全部数值从这里取）。</summary>
    public ValRulesData Rules { get; }

    /// <summary>结构索引（预扫描）。安全规则不应依赖。</summary>
    public StructureIndex Structure { get; }

    /// <summary>作业配置（<c>config.ini</c> 优先，其次 CONFIG_BLOCK；<c>filament_map</c> 以配置块为准）；都没有为 null。</summary>
    public ConfigValues? Config { get; }

    /// <summary>作业限值（配置优先，缺省取数据文件）。</summary>
    public JobLimits Limits { get; }

    public Interpreter Interpreter { get; }

    /// <summary>调用方 <c>config.ini</c> 中 <c>filament_map</c> 的原文（不用于换算，只供 X-STRUCTURE.19 比较）；没有为 null。</summary>
    public string? IniFilamentMap { get; init; }

    /// <summary>
    /// 调用方声明输入是本引擎刚写出的 G-code（<c>slice</c> 内部校验）。软件名由调用方给出，
    /// 不能凭生成行认定我方输出；单独校验文件时为 false，另按生成行软件名是否为库名占位判断。
    /// </summary>
    public bool OwnOutput { get; init; }

    public MachineState State => Interpreter.State;

    /// <summary>报告一条发现项：消息为消息表条目 <paramref name="messageId"/>（规则子项号或其变体）代入 <paramref name="args"/>（按表中次序）。</summary>
    public void Report(string rule, Severity severity, long line, string messageId, params Messages.MessageArg[] args) =>
        sink(new Finding(rule, severity, line, Messages.MessageTable.Text(messageId, args)));
}
