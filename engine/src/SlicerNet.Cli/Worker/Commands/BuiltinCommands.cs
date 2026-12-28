using System.Runtime.CompilerServices;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 分流逻辑在 <see cref="FrontWorker"/> 内的内建命令的能力表行，及带我方身份的 <c>hello</c> / <c>engine</c>。只声明，不改分流。第二组为没有原版 Worker 时的行。
/// </summary>
internal static class BuiltinCommands
{
    [ModuleInitializer]
    internal static void Register()
    {
        WorkerCommandRegistry.Declare(new("hello", CommandHandling.Partial, "forwarded, also while a SliceCore job runs; the reply's data gains sliceCore (engine identity and this table)",
            (CommandHandling.Self, "answered by SliceCore: no reference worker, nativeReady false; data carries sliceCore")));
        WorkerCommandRegistry.Declare(new("engine", CommandHandling.Partial, "forwarded, also while a SliceCore job runs; the reply's data gains sliceCore (engine identity and this table)",
            (CommandHandling.Self, "answered by SliceCore: NativeUnavailable (no native engine); data carries sliceCore")));
        WorkerCommandRegistry.Declare(new("slice", CommandHandling.Partial, "judged by SliceCore: R0 output by SliceCore, R1 forwarded whole, R2/R3 refused, R4 cancelled; while a SliceCore job runs other commands answer Busy, except hello, engine, reserve-slice-output, scene-move-commit-candidate, tco-switches with a payload and the scene-move diagnostics when not enabled (forwarded) and set-language",
            (CommandHandling.Partial, "judged by SliceCore: R0 output by SliceCore; R1 refused with E-WRK-NO-UPSTREAM (no reference worker); R2/R3 refused, R4 cancelled")));
        WorkerCommandRegistry.Declare(new("cancel", CommandHandling.Partial, "SliceCore's own jobs cancelled here (data.delivered); others forwarded",
            (CommandHandling.Self, "SliceCore's own jobs cancelled here; any other job: Success, delivered false")));
        WorkerCommandRegistry.Declare(new("set-language", CommandHandling.Partial, "while a SliceCore job runs: answered Success {applied: false}, forwarded after the job; otherwise forwarded",
            (CommandHandling.Self, "answered by SliceCore: payload checked as the reference does, Success {applied: false} (SliceCore does not translate; messages come with codes and the English message table)")));
        WorkerCommandRegistry.Declare(new("shutdown", CommandHandling.Partial, "SliceCore's job cancelled first, then forwarded",
            (CommandHandling.Self, "SliceCore's job cancelled, Success, then the worker exits")));
        WorkerCommandRegistry.Declare(new("tco-job-query", CommandHandling.Forwarded, "forwarded (the reference worker owns TCO jobs; Busy while a SliceCore job runs)",
            (CommandHandling.Self, "answered by SliceCore from its retained job (one per worker, kept until the next slice or tco-job-release; checks and texts as the reference worker)")));
        WorkerCommandRegistry.Declare(new("tco-job-time-table", CommandHandling.Forwarded, "forwarded (the reference worker owns TCO jobs; Busy while a SliceCore job runs)",
            (CommandHandling.Self, "answered by SliceCore from its retained job (rows [model_time_s, byte_offset, layer, toolchange_index]; end checks as the reference worker)")));
        // 功能声明，不是命令：应用见到这一行才在切片里带尺寸校准套用表；真收到同名请求回 Unsupported。
        WorkerCommandRegistry.Declare(new(FrontWorker.DimensionCalibrationFeature, CommandHandling.Self,
            "slice / project-slice take dimensionCalibration (D-DIM-003)",
            (CommandHandling.Self, "slice / project-slice take dimensionCalibration (D-DIM-003)")));
        // 功能声明：应用见到这一行才保存尺寸校准、改"套用"勾。
        WorkerCommandRegistry.Declare(new(FrontWorker.UserPresetPatchFeature, CommandHandling.Self,
            "user-preset-command takes op patch and save extensions: user filament preset keys and u1tco_dimcal members (D-DIM-003 16.3)",
            (CommandHandling.Self, "user-preset-command takes op patch and save extensions: user filament preset keys and u1tco_dimcal members (D-DIM-003 16.3)")));
        // 功能声明：应用见到这一行才在工程模式的 project-open 与 project-filament-preset 里带用户预设目录。
        WorkerCommandRegistry.Declare(new(FrontWorker.ProjectUserFilamentFeature, CommandHandling.Self,
            "project-open / project-filament-preset take userPresetDirectory: user filament presets in a project (D-PRJ-006)",
            (CommandHandling.Self, "project-open / project-filament-preset take userPresetDirectory: user filament presets in a project (D-PRJ-006)")));
        // 功能声明：应用见到这一行才在切割请求里带翻转、切割为零件与两半分开。
        WorkerCommandRegistry.Declare(new(FrontWorker.CutOptionsFeature, CommandHandling.Self,
            "cut-model / project-cut take flipUpper, flipLower, cutToParts and separateHalves (D-CUT-002)",
            (CommandHandling.Self, "cut-model / project-cut take flipUpper, flipLower, cutToParts and separateHalves (D-CUT-002)")));
        // 功能声明：应用见到这一行才让切割的"燕尾榫"模式可选、才在切割请求里带 groove。
        WorkerCommandRegistry.Declare(new(FrontWorker.CutGrooveFeature, CommandHandling.Self,
            "cut-model / project-cut take groove (dovetail cut) and are accepted, cancellable commands with progress (D-CUT-002 section 7)",
            (CommandHandling.Self, "cut-model / project-cut take groove (dovetail cut) and are accepted, cancellable commands with progress (D-CUT-002 section 7)")));
        // 功能声明：应用见到这一行才在塔占位请求里带 optimalSpacing，自动摆塔。
        WorkerCommandRegistry.Declare(new(FrontWorker.WipeTowerOptimalFeature, CommandHandling.Self,
            "wipe-tower-estimate / project-wipe-tower-estimate take optimalSpacing: the prime tower corner beside the models (D-TWC-011)",
            (CommandHandling.Self, "wipe-tower-estimate / project-wipe-tower-estimate take optimalSpacing: the prime tower corner beside the models (D-TWC-011)")));
        WorkerCommandRegistry.Declare(new("tco-job-release", CommandHandling.Forwarded, "forwarded (the reference worker owns TCO jobs; Busy while a SliceCore job runs)",
            (CommandHandling.Self, "answered by SliceCore: releases its retained job; an unknown job is Success")));
    }
}
