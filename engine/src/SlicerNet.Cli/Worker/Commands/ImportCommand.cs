using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>import</c>：先回 accepted，后台导入，成功后一次换入会话。取消在发布前到达时回 Cancelled，会话不变。应答带 <c>importReport</c> 与 <c>sceneValidation</c>。
/// 请求里有 <c>processFollowsNozzle</c> / <c>nozzleFilamentEnabled</c> 任一字段（true 或 false）时，带设置的 3MF 读入后照原版打开工程
/// （<see cref="ProjectOpen"/>；两个开关只决定逐头组合，都为 false 时是不逐头的组合）；两个字段都没有时与原先完全相同。
/// </summary>
internal sealed class ImportCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("import", CommandHandling.Self, "document session: SliceCore imports into its own session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ImportCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        string? path;
        string? ownedPath = null;
        string? restoreSha = null;
        string? sourceFile;
        int plate;
        bool follows = false, nozzleFilament = false, open = false, autoGenerate = false;
        try
        {
            if (!Flag(request, "processFollowsNozzle", out follows, ref open) || !Flag(request, "nozzleFilamentEnabled", out nozzleFilament, ref open))
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "import processFollowsNozzle and nozzleFilamentEnabled must be booleans.");
                return true;
            }

            // autoGenerateGradients：宿主开关"自动生成混色渐变"（可缺省，缺省关），同 project-open；导入时按它规整耗材号。
            if (request.HasPayload("autoGenerateGradients", out JsonElement ag) && ag.ValueKind is not JsonValueKind.Null)
            {
                if (ag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    DocumentSessionHost.Reply(request, context, "InvalidArgument", "import autoGenerateGradients must be a boolean.");
                    return true;
                }

                autoGenerate = ag.ValueKind == JsonValueKind.True;
            }

            // sourceFile：用户文件的真实路径（可缺省），只写进来源记录。
            if (!SourceFileField.TryRead(request.HasPayload("sourceFile", out JsonElement sf) ? sf : default, out sourceFile))
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", SourceFileField.Message("import"));
                return true;
            }

            // ownedSha256：应用撤销 / 重做后重新载入文档的输入时给出它的 SHA-256（可缺省）；命中最近写出的状态时直接换回那份状态，不再解析文件，
            // 否则照常读文件，各对象、零件、副本、贴花取回本会话给过这份文件的编号（D-SES-001 第 10 节）。
            if (request.HasPayload("ownedSha256", out JsonElement os) && os.ValueKind is not JsonValueKind.Null)
            {
                if (os.ValueKind != JsonValueKind.String || os.GetString() is not { Length: 64 } shaText || !IsLowerHex(shaText))
                {
                    DocumentSessionHost.Reply(request, context, "InvalidArgument", "import ownedSha256 must be a lower-case SHA-256 hex string.");
                    return true;
                }

                restoreSha = shaText;
            }

            path = request.PayloadString("path");
            plate = request.HasPayload("plateIndex", out JsonElement p) && p.ValueKind != JsonValueKind.Null ? p.GetInt32() : 0;
            if (request.HasPayload("allPlates", out JsonElement all) && all.ValueKind == JsonValueKind.True)
            {
                plate = -1;
            }

            if (request.HasPayload("ownedPath", out JsonElement owned) && owned.ValueKind != JsonValueKind.Null
                && (owned.ValueKind != JsonValueKind.String || !DocumentSessionHost.IsValidPath(owned.GetString())))
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "import ownedPath must be a new owned .3mf path.");
                return true;
            }

            if (owned.ValueKind == JsonValueKind.String)
            {
                ownedPath = owned.GetString();
            }
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "import payload is invalid.");
            return true;
        }

        if (path is null)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "import requires path.");
            return true;
        }

        // 打开工程要预设库（--resources）。
        PresetLibrary? library = null;
        if (open)
        {
            library = PresetCommandSupport.Library(context);
            if (library is null)
            {
                DocumentSessionHost.Reply(request, context, "ConfigurationInvalid", PresetCommandSupport.NoResources);
                return true;
            }
        }

        DocumentSession session = DocumentSessionHost.Session;
        if (!session.TryBeginEdit())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        var importRequest = new ImportRequest(path, plate)
        {
            AutoGenerateGradients = autoGenerate,
            SourceFile = sourceFile,
            NumbersOf = restoreSha is null ? null : sha => DocumentSessionHost.NumbersOf(path, sha),
        };
        var compose = library is null ? null : new ProjectCompose(follows, nozzleFilament, library);
        // 只有不另写 owned、不按逐头规则打开的重新载入才换回登记的状态。
        string? restore = compose is null && ownedPath is null ? restoreSha : null;
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, importRequest, ownedPath, compose, restore, cts.Token)));
        return true;
    }

    private static bool IsLowerHex(string text)
    {
        foreach (char c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>读工程后照原版打开的输入（请求两个开关与预设库）。</summary>
    private sealed record ProjectCompose(bool ProcessFollowsNozzle, bool NozzleFilamentEnabled, PresetLibrary Library);

    /// <summary>可选布尔字段：没有或 null 为 false；给了布尔时 <paramref name="present"/> 置 true；不是布尔时返回 false。</summary>
    private static bool Flag(WorkerRequest request, string name, out bool value, ref bool present)
    {
        value = false;
        if (!request.HasPayload(name, out JsonElement e) || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = e.ValueKind == JsonValueKind.True;
        present = true;
        return true;
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, ImportRequest importRequest, string? ownedPath, ProjectCompose? compose, string? restoreSha,
        CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keepWritten = false;
        DocumentState? warm = null;
        try
        {
            DocumentState current = session.Current;
            // 换回只在读文件会得到同一份状态时：同一模式，且读全部盘（-1），或读第 0 盘而文件至多一块盘（读入只保留所选盘）；盘号同读入（全部盘时 0）。
            DocumentState? restored = restoreSha is null ? null : DocumentSessionHost.RestorableOwnedState(importRequest.Path, restoreSha);
            if (restored is not null && (restored.Mode != current.Mode || !(importRequest.PlateIndex == -1 || (importRequest.PlateIndex == 0 && restored.Plates.Length <= 1))))
            {
                restored = null;
            }

            restored = restored is null ? null : restored with { PlateIndex = 0 };

            SessionOutcome outcome = restored is not null ? SessionOutcome.Ok(restored) : DocumentImport.Run(current, importRequest, cancel);
            DocumentNumbers? numbers = outcome.Numbers;
            cancel.ThrowIfCancellationRequested();
            if (compose is not null)
            {
                outcome = ProjectOpen.Compose(outcome, importRequest.Path, compose.ProcessFollowsNozzle, compose.NozzleFilamentEnabled, compose.Library);
                cancel.ThrowIfCancellationRequested();
            }

            if (outcome.Succeeded && ownedPath is not null)
            {
                outcome = WriteOwned(outcome, ownedPath, out written);
                cancel.ThrowIfCancellationRequested();
            }

            if (!outcome.Succeeded)
            {
                // 失败的导入清掉上一次的导入报告（原版同样如此），场景不变；与取消同锁，已确认的取消不再改状态。
                bool? finished = DocumentSessionHost.TryPublish(request.Key, () =>
                    current.ImportReportJson is null || session.TryCommit(current.Revision, current with { ImportReportJson = null }, out _));
                if (finished is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                frame = DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
            }
            else
            {
                DocumentState committed = current;
                bool? published = DocumentSessionHost.TryPublish(request.Key, () =>
                {
                    // 原版留存作业的释放在取消锁内、换入之前；释放失败则不换入，回 Busy。
                    return DocumentSessionHost.ReleaseUpstreamJobs() is null && session.TryCommit(current.Revision, outcome.State!, out committed);
                });
                if (published is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                keepWritten = published == true;
                if (published == false)
                {
                    frame = DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
                }
                else
                {
                    warm = committed;
                    if (written is null)
                    {
                        // 写了 owned 文件时文档的输入是它，编号在写出时已经记下。
                        DocumentSessionHost.RememberNumbers(committed.Source, numbers);
                    }

                    string? report = committed.ImportReportJson;
                    DocumentSessionHost.OwnedRegistration? owned = written;
                    frame = DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
                    {
                        w.WriteStartObject();
                        owned?.WriteSha(w); // 只含几何的文件写了放置后的 owned 3MF 时
                        w.WritePropertyName("importReport");
                        if (report is null)
                        {
                            w.WriteNullValue();
                        }
                        else
                        {
                            w.WriteRawValue(report);
                        }

                        w.WritePropertyName("sceneValidation");
                        SceneValidation.WriteValue(w, committed);
                        w.WriteEndObject();
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            frame = DocumentSessionHost.Result(request, "Cancelled", "Import cancelled before publish");
        }
#pragma warning disable CA1031 // 后台导入的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Import failed unexpectedly."));
        }
        finally
        {
            DocumentSessionHost.EndOperation(request.Key);
            session.EndOperation();
            if (written is not null && !keepWritten)
            {
                // 未发布（失败、取消、忙碌）时撤销登记并删掉已写的 owned 文件。
                DocumentSessionHost.DiscardOwned(written);
            }
        }

        // 先释放忙碌槽、再发结果帧：应用收到结果后立即发来的命令不会误判为 Busy。
        context.Reply(frame);
        if (warm is not null)
        {
            // 结果帧发出之后，在后台先算好克隆、粘贴第一次要用的记忆（D-PERF-010 第 6 期 I3）；只填记忆，出错不影响会话。
            _ = Task.Run(() =>
            {
                try
                {
                    SessionWarmup.Warm(warm, CancellationToken.None);
                }
#pragma warning disable CA1031 // 预热只填记忆：任何意外都丢掉，之后照常现算
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>请求带 ownedPath 时：只含几何的文件把放置后的场景写成 owned 3MF，报告加 <c>placedInput: true</c>；带设置的文件不写，报 <c>placedInput: false</c>。路径不合回
    /// InvalidArgument，写失败回 IoError。</summary>
    private static SessionOutcome WriteOwned(SessionOutcome outcome, string ownedPath, out DocumentSessionHost.OwnedRegistration? written)
    {
        written = null;
        DocumentState state = outcome.State!;
        if (!outcome.GeometryOnly)
        {
            return outcome with { State = state with { ImportReportJson = DocumentImport.WithPlacedInput(state.ImportReportJson!, false) } };
        }

        if (InstanceTransformEdit.CheckOwnedPath(ownedPath, out string? full) is { } bad)
        {
            return SessionOutcome.Fail("InvalidArgument", bad);
        }

        DocumentState placed = state with { ImportReportJson = DocumentImport.WithPlacedInput(state.ImportReportJson!, true) };
        // 放置后的文件成为文档源：应用以它为文档输入、删掉交来的输入副本，之后的 owned 写出读它。
        if (DocumentSessionHost.WriteOwned(placed, full!, becomesSource: true, CancellationToken.None, out _, out written, out DocumentState? rebased) is { } failed)
        {
            return SessionOutcome.Fail("IoError", failed);
        }

        return outcome with { State = rebased! };
    }
}
