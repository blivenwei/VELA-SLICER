using System;

namespace SlicerNet.Core.Macro;

/// <summary>The 13 template keys that are evaluated at a G-code insertion point (filament start/end are separate keys).</summary>
public enum InsertionPoint
{
    MachineStart,
    MachineEnd,
    BeforeLayerChange,
    LayerChange,
    ChangeFilament,
    FilamentStart,
    FilamentEnd,
    MachinePause,
    TemplateCustom,
    TimeLapse,
    PrintingByObject,
    ChangeExtrusionRole,

    /// <summary><c>file_start_gcode</c>：文件第一行之前；变量与 <see cref="MachineStart"/> 相同（原版两者用同一个占位符解析器状态）。</summary>
    FileStart,
}

/// <summary>One insertion-point evaluation request from the writer; <paramref name="CurrentFilament"/> (logical, at the start of the
/// evaluation) drives <c>current_extruder</c> and <c>current_head</c>.</summary>
public sealed record MacroCall(InsertionPoint Point, string TemplateName, MacroInjection Injection, MacroStateIn State, int CurrentFilament, MacroTempOverride? TempOverride = null);

/// <summary>
/// 塔接口层的换入耗材温度覆盖〔Lix 3bd21e04 GCode.cpp toolchange_temp_override〕：<c>temperature</c>、<c>first_layer_temperature</c>、
/// <c>nozzle_temperature</c>、<c>nozzle_temperature_initial_layer</c> 的第 <paramref name="Filament"/> 个元素与 <c>new_filament_temp</c> 取
/// <paramref name="TempC"/>。
/// </summary>
public sealed record MacroTempOverride(int Filament, int TempC);

public sealed class MacroResult
{
    internal MacroResult(string text, MacroStateOut state, CommandScan scan)
    {
        Text = text;
        State = state;
        Scan = scan;
    }

    /// <summary>Expanded text, normalized (LF only, final LF added when non-empty).</summary>
    public string Text { get; }

    public MacroStateOut State { get; }

    public CommandScan Scan { get; }

    /// <summary>
    /// The expansion before normalization was empty or ended with a line break. Callers that append their own LF after the raw text
    /// (the original's role-change templates) write one more empty line in that case.
    /// </summary>
    public bool RawEndsWithBreak { get; init; }
}

public readonly record struct MacroOutcome(MacroResult? Result, MacroDiagnostic? Diagnostic)
{
    public bool IsSuccess => Result is not null;
}
