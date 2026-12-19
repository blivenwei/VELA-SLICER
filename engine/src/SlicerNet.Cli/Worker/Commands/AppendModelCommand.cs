using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>append-model</c>：先回 accepted，后台把文件中的对象追加到会话末尾，成功后一次换入。<c>snapshotOnly</c> 时只把当前场景（含盘记录）写到 ownedPath，
/// 不改状态、不释放作业（应用的"复制"）。载荷检查照应用 Worker〔RC2 WorkerHost.cs StartAppend〕，只收七个键；
/// <c>filamentMap</c>（源 → 目标耗材映射）的项数与目标号在受理后由 <see cref="DocumentAppend"/> 校验。应答同 import；快照应答无 data。
/// </summary>
internal sealed class AppendModelCommand : IWorkerCommand
{
    private const string PathMessage = "append-model needs a model path.";
    private const string OwnedMessage = "append-model ownedPath must be a new owned .3mf path.";
    private const string ShapeMessage = "append-model takes path, ownedPath, plate, members, placeCopies, nearestCell, snapshotOnly, sourceFile and filamentMap.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("append-model", CommandHandling.Self, "document session: SliceCore appends into its own session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new AppendModelCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (!TryParse(request.Payload, out Parsed? parsed, out string? error))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", error);
            return true;
        }

        // owned 路径形状（新的 .3mf、父目录存在）在受理前检查。
        string? ownedFull = null;
        if (parsed!.OwnedPath is not null && InstanceTransformEdit.CheckOwnedPath(parsed.OwnedPath, out ownedFull) is { } bad)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", bad);
            return true;
        }

        if (parsed.SnapshotOnly && ownedFull is null)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "Snapshot requires ownedPath");
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        // 复制快照（snapshotOnly）不改状态：只占槽、不取消在途的切片前检查，检查正在冷生成的子模型由快照等它写完共用（D-PERF-010 第 6 期 I7）；
        // 粘贴照旧取消检查，应用随后对新修订重新检查。
        if (!(parsed.SnapshotOnly ? session.TryBeginOperation() : session.TryBeginEdit()))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        if (parsed.SnapshotOnly)
        {
            DocumentSessionHost.Track(Task.Run(() => RunSnapshot(request, context, ownedFull!, cts.Token)));
        }
        else
        {
            var appendRequest = new AppendRequest(parsed.Path, parsed.Plate, parsed.Members) { SourceFile = parsed.SourceFile, FilamentMap = parsed.FilamentMap, PlaceCopies = parsed.PlaceCopies, NearestCell = parsed.NearestCell };
            DocumentSessionHost.Track(Task.Run(() => Run(request, context, appendRequest, ownedFull, cts.Token)));
        }

        return true;
    }

    /// <summary>快照：只读当前状态写 owned 3MF；不改状态、不释放原版作业。取消或失败时删掉已写的文件。</summary>
    private static void RunSnapshot(WorkerRequest request, WorkerCommandContext context, string ownedPath, CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keep = false;
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (DocumentSessionHost.WriteOwned(session.Current, ownedPath, becomesSource: false, CancellationToken.None, out _, out written, out DocumentState? snapshotState) is { } failed)
            {
                frame = DocumentSessionHost.Result(request, "IoError", failed);
            }
            else
            {
                bool? finished = DocumentSessionHost.TryPublish(request.Key, () => true);
                if (finished is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                keep = true;
                DocumentSessionHost.OwnedRegistration snapshot = written!;
                DocumentSessionHost.RememberClipboard(snapshot, snapshotState!);
                frame = DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
                {
                    w.WriteStartObject();
                    snapshot.WriteSha(w);
                    w.WriteEndObject();
                });
            }
        }
        catch (OperationCanceledException)
        {
            frame = DocumentSessionHost.Result(request, "Cancelled", "Snapshot cancelled");
        }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Snapshot failed unexpectedly."));
        }
        finally
        {
            DocumentSessionHost.EndOperation(request.Key);
            session.EndOperation();
            if (written is not null && !keep)
            {
                DocumentSessionHost.DiscardOwned(written);
            }
        }

        context.Reply(frame);
    }

    private static void Run(WorkerRequest request, WorkerCommandContext context, AppendRequest appendRequest, string? ownedPath, CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keepWritten = false;
        try
        {
            DocumentState current = session.Current;
            if (appendRequest.Members is not null)
            {
                // 粘贴本会话的剪贴板快照：用写出它时的状态，不解析文件（D-PERF-010 4.4）。
                appendRequest = appendRequest with { Clipboard = DocumentSessionHost.ClipboardState(appendRequest.Path, cancel) };
            }

            SessionOutcome outcome = DocumentAppend.Run(current, appendRequest, cancel);
            cancel.ThrowIfCancellationRequested();
            if (outcome.Succeeded && ownedPath is not null)
            {
                // owned 3MF 在 Success 之前写好（G4），应用随即哈希它；写失败回 IoError，状态不变。
                if (DocumentSessionHost.WriteOwned(outcome.State!, ownedPath, CancellationToken.None, out _, out written) is { } failed)
                {
                    outcome = SessionOutcome.Fail("IoError", failed);
                }

                cancel.ThrowIfCancellationRequested();
            }

            if (!outcome.Succeeded)
            {
                // 失败的追加不动会话（原版只在成功时换入导入报告）；与取消同锁判断，已确认的取消回 Cancelled。
                if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
                {
                    throw new OperationCanceledException(cancel);
                }

                frame = DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
            }
            else
            {
                DocumentState committed = current;
                bool? published = DocumentSessionHost.TryPublish(request.Key, () =>
                    DocumentSessionHost.ReleaseUpstreamJobs() is null && session.TryCommit(current.Revision, outcome.State!, out committed));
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
                    string? report = committed.ImportReportJson;
                    DocumentSessionHost.OwnedRegistration? owned = written;
                    // 粘贴：新对象的涂色是否逐份照搬源对象（D-PERF-010 第 6 期 I5），应用据此不再导出整模型涂色摘要核对。
                    bool? paintCopies = appendRequest.Members is { } members ? PaintEdit.PastedPaintCopies(current, committed, members) : null;
                    frame = DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
                    {
                        w.WriteStartObject();
                        owned?.WriteSha(w);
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
                        if (paintCopies is { } same)
                        {
                            w.WriteBoolean("paintCopies", same);
                        }

                        w.WriteEndObject();
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            frame = DocumentSessionHost.Result(request, "Cancelled", "Append cancelled before publish");
        }
#pragma warning disable CA1031 // 后台追加的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Append failed unexpectedly."));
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

        // 先释放忙碌槽、再发结果帧（同 import）。
        context.Reply(frame);
    }

    private sealed record Parsed(string Path, string? OwnedPath, int Plate, IReadOnlyList<(int, int)>? Members, bool SnapshotOnly, string? SourceFile, IReadOnlyList<int>? FilamentMap,
        bool PlaceCopies, bool NearestCell);

    /// <summary>载荷：只收 path / ownedPath / plate / members / placeCopies / nearestCell / snapshotOnly / sourceFile / filamentMap；类型不对回 InvalidArgument。</summary>
    private static bool TryParse(JsonElement payload, out Parsed? parsed, out string? error)
    {
        parsed = null;
        error = ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? path = null, owned = null, sourceFile = null;
        int plate = 0;
        bool snapshot = false, placeCopies = false, nearestCell = false;
        List<(int, int)>? members = null;
        List<int>? filamentMap = null;
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            JsonElement v = p.Value;
            switch (p.Name)
            {
                case "path":
                    path = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    break;
                case "ownedPath":
                    if (v.ValueKind != JsonValueKind.Null)
                    {
                        if (v.ValueKind != JsonValueKind.String || !DocumentSessionHost.IsValidPath(v.GetString()))
                        {
                            error = OwnedMessage;
                            return false;
                        }

                        owned = v.GetString();
                    }

                    break;
                case "sourceFile":
                    // 用户文件的真实路径（可缺省），只写进来源记录。
                    if (!SourceFileField.TryRead(v, out sourceFile))
                    {
                        error = SourceFileField.Message("append-model");
                        return false;
                    }

                    break;
                case "plate":
                    if (v.ValueKind != JsonValueKind.Null && (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out plate)))
                    {
                        return false;
                    }

                    break;
                case "snapshotOnly":
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                    {
                        return false;
                    }

                    snapshot = v.ValueKind == JsonValueKind.True;
                    break;
                case "placeCopies":
                    // 成员表里重复的项每份都摆放（克隆一次粘贴多份）；缺省只摆第一份（铺满打印板随后自己摆）。
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                    {
                        return false;
                    }

                    placeCopies = v.ValueKind == JsonValueKind.True;
                    break;
                case "nearestCell":
                    // 克隆不排列：每份照原版放到离源最近的空格（D-PERF-010 第 6 期 I2b），优先于 placeCopies。
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                    {
                        return false;
                    }

                    nearestCell = v.ValueKind == JsonValueKind.True;
                    break;
                case "filamentMap":
                    // 源 → 目标耗材映射：null 或整数数组；项数与目标号的界在受理后校验。
                    if (v.ValueKind != JsonValueKind.Null && (filamentMap = FilamentMapField.Read(v)) is null)
                    {
                        return false;
                    }

                    break;
                case "members":
                    if (v.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (v.ValueKind != JsonValueKind.Array)
                    {
                        error = "No clipboard instances";
                        return false;
                    }

                    members = [];
                    foreach (JsonElement m in v.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object
                            || !m.TryGetProperty("objectIndex", out JsonElement oi) || oi.ValueKind != JsonValueKind.Number || !oi.TryGetInt32(out int o)
                            || !m.TryGetProperty("instanceIndex", out JsonElement ii) || ii.ValueKind != JsonValueKind.Number || !ii.TryGetInt32(out int i))
                        {
                            error = "Invalid clipboard instance";
                            return false;
                        }

                        members.Add((o, i));
                    }

                    break;
                default:
                    return false;
            }
        }

        if (!DocumentSessionHost.IsValidPath(path))
        {
            error = PathMessage;
            return false;
        }

        parsed = new Parsed(path!, owned, plate, members, snapshot, sourceFile, filamentMap, placeCopies, nearestCell);
        error = null;
        return true;
    }
}

/// <summary><c>filamentMap</c> 载荷（<c>append-model</c> 与 <c>project-append</c> 共用）：整数数组（int32，至多 4096 项）；不是数组或有项不是整数时为 null。</summary>
internal static class FilamentMapField
{
    public static List<int>? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 4096)
        {
            return null;
        }

        var map = new List<int>(value.GetArrayLength());
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int target))
            {
                return null;
            }

            map.Add(target);
        }

        return map;
    }
}
