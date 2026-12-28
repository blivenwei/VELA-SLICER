using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 切片前检查（D-VAL-003）：每次改动后不切片地判出"现在按切片会不会被拒、会出哪些 validate 警告"，照官方 2.4.1 <c>update_background_process</c>
/// 每次应用后的 <c>background_process.validate</c>（Plater.cpp 13594–13640）。单一来源：与切片同一份输入（模型模式同 <see cref="SessionBedTypeCheck"/> 的会话 3MF 加会话配置，
/// 工程同 <c>project-slice</c> 的按盘派生暂存 3MF 加派生配置）、同一组准备参数与挪塔重准备（<see cref="PipelineBackend.PreSliceCheck"/>）、同一张阶段表执行到 P2；
/// 模型模式另照切片前的两项预检（逐层间隙 <see cref="SceneValidation.SlicePrecheck"/>、贴花派生失败 <see cref="DecalDerivation.SliceError"/>，FrontWorker.RunJob）。
/// 应答的警告由切片应答的同一函数（<see cref="WorkerSliceJob.SliceExtras"/>）从同形的 warnings.json / report.json 选出与写出。热床与耗材的拦切与提示（D-BED-001 §5）并入同一次准备：
/// 当前盘在本次准备上判（<see cref="SliceRunner.BedTypeCheck"/>），其余盘的冷打钢板拦切照 <see cref="SessionBedTypeCheck"/>；为免两张卡，错误与警告里不再列它们。
/// </summary>
internal static class SessionSliceCheck
{
    /// <summary>检查结果的一项错误：<see cref="Kind"/> 为 <c>scene</c>（场景校验，退出码 5）、<c>safety</c>（安全拒绝 R2）、<c>unsupported</c>（独立运行时拒切的 R1）、<c>input</c>（P1 准备失败）。
    /// <see cref="Message"/> 为英文原文，<see cref="Text"/> 有消息号时给出（应用按界面语言渲染）。</summary>
    internal sealed record Error(string Kind, string Message, MessageText? Text, IReadOnlyList<KeyValuePair<string, string?>>? HintParams = null, string? HintKey = null,
        string? ObjectName = null, string? OptKey = null);

    /// <summary>一次检查：错误、切片应答形状的 <c>warnings</c>（JSON 数组原文）、热床判定（当前盘与被拦切的盘）、本次准备是否挪了塔位。</summary>
    internal sealed record Outcome(IReadOnlyList<Error> Errors, string WarningsJson, SessionBedTypeCheck.Outcome Bed, bool Checked)
    {
        public static Outcome Empty { get; } = new([], "[]", new SessionBedTypeCheck.Outcome(null, []), false);
    }

    /// <summary>热床判定自有的拦切原因与提示：不进错误 / 警告列表（由 <c>bedType</c> 一段给出）。</summary>
    private const string BedRefusalCode = "BED_TYPE_FILAMENT_REFUSED";

    private const string BedWarningPrefix = "W-BED-";

    /// <summary>模型模式：<paramref name="activePlate"/> 为 0 起盘序号。多盘时照切片（应用带 <c>restrictPlate</c>）导入全部盘、限当前盘；当前盘没有可打印实例时不判（官方空盘不 validate）。
    /// <paramref name="standalone"/>：没有原版可回退（R1 即拒切，列为错误）。</summary>
    public static Outcome Model(DocumentState state, int activePlate, bool standalone, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.IsEmpty)
        {
            return Outcome.Empty;
        }

        bool multi = state.Plates.Length > 1;
        if (multi && !SceneValidation.PlateHasPrintable(state, activePlate))
        {
            return Outcome.Empty;
        }

        var errors = new List<Error>();

        // 切片前的预检（FrontWorker.RunJob 同序）：逐层间隙只在单盘时判（多盘切片带 restrictPlate，不预检）；贴花派生失败。
        if (!multi && SceneValidation.SlicePrecheck(state) is { } clearance)
        {
            errors.Add(new Error("scene", clearance.Message, null, ObjectName: clearance.ObjectName, OptKey: clearance.OptKey));
        }

        if (DecalDerivation.SliceError(state) is { } decalFailed)
        {
            errors.Add(new Error("scene", decalFailed, null));
        }

        Outcome checkedPlate = Staged(DecalDerivation.Refresh(state), null, state.MixConfig.ToJson(), 1, multi ? activePlate : null, importSpaceIndices: false, null, standalone, cancellation);
        SessionBedTypeCheck.Outcome others = SessionBedTypeCheck.Model(state, activePlate, skipActive: true);
        var blocked = new List<ulong>(others.Blocked);
        if (checkedPlate.Bed.Active?.Refusal is not null)
        {
            blocked.Add((ulong)activePlate);
        }

        return new Outcome([.. errors, .. checkedPlate.Errors], checkedPlate.WarningsJson, new SessionBedTypeCheck.Outcome(checkedPlate.Bed.Active, [.. blocked.Order()]), true);
    }

    /// <summary>工程：当前盘（盘实体号）照 <c>project-slice</c> 派生、暂存后检查；其余盘只判冷打钢板拦切。盘没有对象时不判。</summary>
    public static Outcome Project(DocumentState current, ProjectFacts facts, ulong activePlate, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(current);
        SessionBedTypeCheck.Outcome others = SessionBedTypeCheck.Project(current, facts, activePlate, skipActive: true);
        if (ProjectLoad.Derive(current, facts, activePlate, out _, out _, out ProjectPlatePlan? plan) is not { } derived || derived.IsEmpty
            || ProjectLoad.FindPlate(current, activePlate) is not { } plate)
        {
            return Outcome.Empty with { Bed = others };
        }

        var errors = new List<Error>();
        if (DecalDerivation.SliceError(derived) is { } decalFailed)
        {
            errors.Add(new Error("scene", decalFailed, null));
        }

        DocumentState view = ProjectLoad.ValidationView(derived, plan!) with { Plates = [plate] };

        // 物体序号换回工程摘要序号：同 project-slice 的 ProjectObjectMap（派生视图的物体次序即暂存场景的物体序号）。
        var staged = new List<(ulong Id, int SummaryIndex)>(view.Objects.Length);
        foreach (DocumentObject o in view.Objects)
        {
            int at = -1;
            for (int i = 0; i < current.Objects.Length; i++)
            {
                if (current.Objects[i].Id == o.Id)
                {
                    at = i;
                    break;
                }
            }

            staged.Add((o.Id, at));
        }

        Outcome checkedPlate = Staged(view, Commands.ProjectSliceCommand.StagedPlatePolicy, derived.Config.ToJson(), 1, null, importSpaceIndices: true,
            ProjectObjectMap.ForProject(staged, null), standalone: true, cancellation);
        var blocked = new List<ulong>(others.Blocked);
        if (checkedPlate.Bed.Active?.Refusal is not null)
        {
            blocked.Add(activePlate);
        }

        return new Outcome([.. errors, .. checkedPlate.Errors], checkedPlate.WarningsJson, new SessionBedTypeCheck.Outcome(checkedPlate.Bed.Active, blocked), true);
    }

    /// <summary>写暂存 3MF（同切片），准备并执行到 P2，整理结局。暂存目录同时放切片应答取警告用的 warnings.json / report.json。</summary>
    private static Outcome Staged(DocumentState state, IPartPolicy? extra, byte[] configuration, int plate, int? restrictPlate, bool importSpaceIndices, ProjectObjectMap? project,
        bool standalone, CancellationToken cancellation)
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("slicecore-slicecheck-");
        try
        {
            string model = Path.Combine(dir.FullName, "model.3mf");
            PartPolicyTable policy = extra is null ? PartPolicyTable.Geometry() : PartPolicyTable.Geometry().Add(extra);
            ThreeMfPackageWriter.Write(state, DocumentSessionHost.StagingGenerator, model, policy, null, replaceExisting: false, stageAsThreeMf: false, System.IO.Compression.CompressionLevel.Fastest, cancellation,
                PackageUse.EngineOnly);
            if (!importSpaceIndices)
            {
                // 模型模式照切片的输入：只作几何，不带源包的工程配置（另一台打印机的工程转来时，那份配置的床会让管线做换床平移，
                // 检查的场景比切片偏出半个床差；负责人 2026-12-09 gnom snow.3mf：实时卡片 (20, 142) → (8, 167)，切片 (13, 135) → (7, 164)）。
                WorkerSliceJob.DropProjectSettings(model);
            }

            byte[] bytes = File.ReadAllBytes(model);
            (M4InputsResult prepared, SliceRequest? request, PreSliceCheckResult? check) =
                PipelineBackend.PreSliceCheck(bytes, importSpaceIndices ? "plate.3mf" : "model.3mf", configuration, plate, restrictPlate, importSpaceIndices, cancellation);
            var errors = new List<Error>();
            BedTypeCheckResult? bed = request is null ? null : SliceRunner.BedTypeCheck(request);
            if (!prepared.IsOk || check is null)
            {
                foreach (SupportReason r in prepared.SafetyReasons)
                {
                    AddReason(errors, r, safety: true);
                }

                if (prepared.SafetyReasons.Count == 0)
                {
                    foreach ((string _, MessageText message) in prepared.Errors)
                    {
                        errors.Add(new Error("input", message.Text, message));
                    }
                }

                return new Outcome(errors, "[]", new SessionBedTypeCheck.Outcome(bed, []), true);
            }

            RunResult result = check.Result;
            BedFitSummary? fit = prepared.Config?.Support.BedFit;
            bool clashed = false;
            foreach (SceneIssue issue in result.Validation?.Errors ?? [])
            {
                // 越床：P2 照原版命令行的两句（E-SLC-NO-PRINTABLE-OBJECT / E-SLC-PARTLY-OUTSIDE-BED，Snapmaker_Orca.cpp）；界面上官方在有实例部分越床（含超高）时出画布的
                // ObjectClashed 一句（GLCanvas3D.cpp 3957–3960、11146–11149），判定不变，只换成界面的句子、点名部分越床的物体。
                if (fit is { PartlyOutsideObject: >= 0 } && issue.Text.Code is "E-SLC-NO-PRINTABLE-OBJECT" or "E-SLC-PARTLY-OUTSIDE-BED")
                {
                    if (!clashed)
                    {
                        MessageText gui = MessageTable.Text("E-SLC-OBJECT-CLASHED");
                        errors.Add(new Error("scene", gui.Text, gui, ObjectName: fit.PartlyOutsideName));
                        clashed = true;
                    }

                    continue;
                }

                errors.Add(new Error("scene", issue.Message, issue.Text, ObjectName: issue.ObjectName, OptKey: issue.OptKey));
            }

            if (result.Failure is { } failure)
            {
                if (failure.Category == Core.Geo.GeoErrorCategory.Precondition && (result.Validation?.Errors.Count ?? 0) == 0)
                {
                    errors.Add(new Error("scene", failure.Text.Text, failure.Text));
                }
                else if (failure.Category == Core.Geo.GeoErrorCategory.Unsupported)
                {
                    // 安全拒绝（R2）照常列；其余"不支持"（R1）只在独立运行时拒切（带原版时整单交原版，切得出）。
                    foreach (SupportReason r in result.Support?.Reasons ?? [])
                    {
                        if (r.IsSafetyReject || standalone)
                        {
                            AddReason(errors, r, r.IsSafetyReject);
                        }
                    }
                }
            }

            File.WriteAllBytes(Path.Combine(dir.FullName, OutputStaging.Warnings), check.WarningsJson);
            File.WriteAllBytes(Path.Combine(dir.FullName, OutputStaging.Report), ValidationWarningsReport(result.Validation));
            string extras = WorkerSliceJob.SliceExtras(dir.FullName, (0, 0), project);
            return new Outcome(errors, WarningsWithoutBed(extras), new SessionBedTypeCheck.Outcome(bed, []), true);
        }
        finally
        {
            try
            {
                dir.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void AddReason(List<Error> errors, SupportReason r, bool safety)
    {
        if (string.Equals(r.Code, BedRefusalCode, StringComparison.Ordinal))
        {
            return; // bedType 一段给出（D-BED-001 §5 的卡片与盘的拦切）
        }

        // 安全拒绝的给用户的话是提示句（切片失败时应答的 message 同取 hint.text）；其余取原因句本身（切片失败时在 E-WRK-NO-UPSTREAM 里带出的同一句）。
        if (safety && r.Hint is { } hint)
        {
            errors.Add(new Error("safety", hint.Text, null, [.. hint.Params.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))], hint.Key));
        }
        else
        {
            errors.Add(new Error(safety ? "safety" : "unsupported", r.Text.Text, r.Text, OptKey: r.Key.Length == 0 ? null : r.Key));
        }
    }

    /// <summary>report.json 中切片应答取警告用的一段（<c>validation.warnings</c>，同 SliceCommand.WriteIssues 的项形）。</summary>
    private static byte[] ValidationWarningsReport(SceneValidationResult? validation)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartObject("validation");
            w.WriteStartArray("warnings");
            foreach (SceneIssue i in validation?.Warnings ?? [])
            {
                w.WriteStartObject();
                w.WriteString("message", i.Message);
                w.WriteString("message_id", i.Text.Code);
                if (i.ObjectName is not null)
                {
                    w.WriteString("objectName", i.ObjectName);
                }

                if (i.OptKey is not null)
                {
                    w.WriteString("optKey", i.OptKey);
                }

                w.WriteStartObject("params");
                foreach (MessageArg a in i.Text.Params)
                {
                    if (a.Value is not null)
                    {
                        w.WriteString(a.Name, a.Value);
                    }
                }

                w.WriteEndObject();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>切片应答 data 的 <c>warnings</c> 数组原文，去掉热床提示（W-BED-*，由 bedType 一段给出）。</summary>
    private static string WarningsWithoutBed(string extras)
    {
        using JsonDocument doc = JsonDocument.Parse(extras);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartArray();
            if (doc.RootElement.TryGetProperty("warnings", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in list.EnumerateArray())
                {
                    if (item.TryGetProperty("message_id", out JsonElement id) && id.ValueKind == JsonValueKind.String
                        && id.GetString()!.StartsWith(BedWarningPrefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    item.WriteTo(w);
                }
            }

            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// 应答 data：<c>{checked, errors, warnings, bedType}</c>。<c>errors</c> 每项 <c>{kind, message, messageId, params, objectName, optKey}</c>（<c>messageId</c> 没有时 null，应用照原文
    /// 显示）；<c>warnings</c> 同切片应答 <c>warnings[]</c>；<c>bedType</c> 同 <c>bed-type-check</c> 的应答（<see cref="SessionBedTypeCheck.Write"/>）。<c>checked</c> 为 false 时没有判（空场景、空盘）。
    /// </summary>
    public static void Write(Utf8JsonWriter w, Outcome outcome, bool project)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(outcome);
        w.WriteStartObject();
        w.WriteBoolean("checked", outcome.Checked);
        w.WriteStartArray("errors");
        foreach (Error e in outcome.Errors)
        {
            w.WriteStartObject();
            w.WriteString("kind", e.Kind);
            w.WriteString("message", e.Message);
            if (e.HintKey is not null)
            {
                w.WriteString("messageId", e.HintKey);
                w.WriteStartObject("params");
                foreach (KeyValuePair<string, string?> p in e.HintParams ?? [])
                {
                    w.WriteString(p.Key, p.Value);
                }

                w.WriteEndObject();
            }
            else if (e.Text is { } text)
            {
                w.WriteString("messageId", text.Code);
                w.WriteStartObject("params");
                foreach (MessageArg a in text.Params)
                {
                    w.WriteString(a.Name, a.Value);
                }

                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("messageId");
            }

            if (e.ObjectName is not null)
            {
                w.WriteString("objectName", e.ObjectName);
            }

            if (e.OptKey is not null)
            {
                w.WriteString("optKey", e.OptKey);
            }

            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WritePropertyName("warnings");
        w.WriteRawValue(outcome.WarningsJson);
        w.WritePropertyName("bedType");
        SessionBedTypeCheck.Write(w, outcome.Bed, project);
        w.WriteEndObject();
    }
}
