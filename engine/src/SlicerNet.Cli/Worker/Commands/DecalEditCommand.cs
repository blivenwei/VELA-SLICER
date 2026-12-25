using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>decal-edit</c>（本库新增命令）：新建、改、删贴花，写 owned 3MF 后换入；应答 <c>{sceneValidation, object, decal, ownedSha256}</c>（object 为贴花所在对象的下标，decal
/// 为贴花会话 ID；删除时两者为 null）。
/// 先回 accepted，后台派生（<see cref="DecalEdit"/>）并写 owned，与取消同锁换入；受理后可用 <c>cancel {jobId}</c> 取消，执行中发进度帧。工程模式由 <c>project-decal-edit</c> 承载。
/// </summary>
internal sealed class DecalEditCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("decal-edit", CommandHandling.Self, "document session: decals (standalone raised text, projected paint) in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new DecalEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (DecalEdit.ParseShape(request.Payload, out string? shape) is not { } ownedPath)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        // 占用长操作槽 → 登记可取消操作 → 回 accepted → 后台执行（照 import）。读循环不再被派生占住，cancel 帧随到随处理。
        DocumentSession session = DocumentSessionHost.Session;
        if (!session.TryBeginEdit())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        DocumentSessionHost.Track(Task.Run(() => Run(request, context, ownedPath, cts.Token)));
        return true;
    }

    /// <summary>（测试用）owned 文件写好、发布之前调它（测试在这里注入取消或修订冲突）。</summary>
    internal static Action? BeforePublishHook { get; set; }

    internal const string CancelledMessage = "Decal edit cancelled before publish";

    /// <summary>受理后的编辑。发布前取消回 Cancelled，会话不变，已写的 owned 文件删掉；其余失败码与文字同受理前的写法，状态不变。</summary>
    private static void Run(WorkerRequest request, WorkerCommandContext context, string ownedPath, CancellationToken cancel)
    {
        DocumentSession session = DocumentSessionHost.Session;
        string frame;
        DocumentSessionHost.OwnedRegistration? written = null;
        bool keep = false;
        int reported = -1;
        object progressGate = new();
        void Progress(int percent)
        {
            // 进度帧：夹在 0..98、只增，写法同 model-plate-op；多个贴花并行派生时从多个线程来。
            percent = Math.Clamp(percent, 0, 98);
            lock (progressGate)
            {
                if (percent > reported)
                {
                    reported = percent;
                    context.Reply(ModelPlateOpCommand.ProgressFrame(request, "decal-edit", percent));
                }
            }
        }

        try
        {
            if (DocumentSessionHost.ReleaseUpstreamJobs() is { } releaseFailed)
            {
                frame = Unpublished(request, "Busy", releaseFailed);
            }
            else
            {
                DocumentState cur = session.Current;
                DecalEditRequest? req = DecalEdit.Decode(request.Payload, ownedPath, MixedFilamentEdit.MaterialCount(cur.MixConfig), out string code, out string? invalid);
                cancel.ThrowIfCancellationRequested();
                if (req is null)
                {
                    frame = Unpublished(request, code, invalid);
                }
                else
                {
                    Progress(5);
                    SessionOutcome r = DecalEdit.ApplyCancellable(cur, req, Progress, cancel);

                    cancel.ThrowIfCancellationRequested();
                    string? sha = null;
                    if (r.Succeeded)
                    {
                        // 换入之前写 owned 3MF：写失败回 IoError，状态不变。写出与读回 SHA 中途可取消。
                        Progress(85);
                        if (DocumentSessionHost.WriteOwned(r.State!, req.OwnedPath, cancel, out sha, out DocumentSessionHost.OwnedRegistration? registration) is { } writeFailed)
                        {
                            r = SessionOutcome.Fail("IoError", writeFailed);
                        }
                        else
                        {
                            written = registration;
                            Progress(95);
                            cancel.ThrowIfCancellationRequested();
                        }
                    }

                    if (!r.Succeeded)
                    {
                        frame = Unpublished(request, r.ErrorCode, r.Message);
                    }
                    else
                    {
                        Progress(98);
                        DocumentState committed = cur;
                        BeforePublishHook?.Invoke();
                        bool? published = DocumentSessionHost.TryPublish(request.Key, () => session.TryCommit(cur.Revision, r.State!, out committed));
                        if (published is null)
                        {
                            throw new OperationCanceledException(cancel);
                        }

                        keep = published == true;
                        frame = keep ? Succeeded(request, committed, req, sha!) : DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            frame = DocumentSessionHost.Result(request, "Cancelled", CancelledMessage);
        }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            frame = DocumentSessionHost.Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, "Decal edit failed unexpectedly."));
        }
        finally
        {
            if (written is not null && !keep)
            {
                // 未发布（失败、取消、忙碌）时撤销本次 owned 登记并删掉已写的文件；先于释放操作槽，免得新请求在这之间复用同一路径。
                DocumentSessionHost.DiscardOwned(written);
            }

            DocumentSessionHost.EndOperation(request.Key);
            session.EndOperation();
        }

        // 先释放忙碌槽、再发结果帧（同 import）。
        context.Reply(frame);
    }

    /// <summary>未发布的结局：与取消同锁判断，已确认的取消回 Cancelled（同 model-plate-op）。</summary>
    private static string Unpublished(WorkerRequest request, string code, string? message)
    {
        if (DocumentSessionHost.TryPublish(request.Key, () => true) is null)
        {
            throw new OperationCanceledException();
        }

        return DocumentSessionHost.Result(request, code, message);
    }

    private static string Succeeded(WorkerRequest request, DocumentState committed, DecalEditRequest req, string sha)
    {
        (int? objectIndex, ulong? decalId) = Locate(committed, req);
        return DocumentSessionHost.Result(request, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, committed);
            if (objectIndex is int oi && decalId is ulong id)
            {
                w.WriteNumber("object", oi);
                w.WriteNumber("decal", id);
                WriteWarnings(w, committed.Objects[oi], id);
            }
            else
            {
                w.WriteNull("object");
                w.WriteNull("decal");
            }

            w.WriteString("ownedSha256", sha);
            w.WriteEndObject();
        });
    }

    /// <summary>成功结果的 <c>warnings</c>（该贴花的 <c>LastGood.Warnings</c> 项 <c>{code, count}</c>，只在非空时写）；<c>clipped-*</c> 项另给被裁掉的面积占比
    /// <c>clippedPercent</c>。</summary>
    private static void WriteWarnings(System.Text.Json.Utf8JsonWriter w, DocumentObject o, ulong decalId)
    {
        DocumentDecal? decal = null;
        foreach (DocumentDecal d in o.Decals)
        {
            decal = d.Id == decalId ? d : decal;
        }

        if (decal is null || o.Manifest?.LastGood is not { } last)
        {
            return;
        }

        bool any = false;
        foreach (DecalWarning x in last.Warnings)
        {
            if (x.DecalKey != decal.Key || DecalDerivation.IsRetiredWarning(x.Code))
            {
                continue;
            }

            if (!any)
            {
                w.WriteStartArray("warnings");
                any = true;
            }

            w.WriteStartObject();
            w.WriteString("code", x.Code);
            w.WriteNumber("count", x.Count);
            if (x.Code.StartsWith("clipped-", System.StringComparison.Ordinal))
            {
                w.WriteNumber("clippedPercent", DecalDerivation.ClippedPercent(o, decal.Key));
            }

            w.WriteEndObject();
        }

        if (any)
        {
            w.WriteEndArray();
        }
    }

    /// <summary>应答的定位：新建独立贴花为最后一个对象的唯一贴花、新建投影贴花为宿主物体的最后一个贴花；修改为原贴花；删除为 null。</summary>
    private static (int?, ulong?) Locate(DocumentState s, DecalEditRequest req)
    {
        if (req.Op == DecalEditOp.Delete)
        {
            return (null, null);
        }

        if ((req.Op == DecalEditOp.Create || req.Op == DecalEditOp.Convert) && req.ObjectIndex is int host)
        {
            // 投影贴花：新贴花追加在宿主物体贴花表末尾。
            return host >= 0 && host < s.Objects.Length && s.Objects[host].Decals.Length > 0 ? (host, s.Objects[host].Decals[^1].Id) : (null, null);
        }

        if (req.Op == DecalEditOp.Create)
        {
            int last = s.Objects.Length - 1;
            return last >= 0 && s.Objects[last].Decals.Length == 1 ? (last, s.Objects[last].Decals[0].Id) : (null, null);
        }

        for (int o = 0; o < s.Objects.Length; o++)
        {
            foreach (DocumentDecal d in s.Objects[o].Decals)
            {
                if (d.Id == req.DecalId)
                {
                    return (o, d.Id);
                }
            }
        }

        return (null, null);
    }
}
