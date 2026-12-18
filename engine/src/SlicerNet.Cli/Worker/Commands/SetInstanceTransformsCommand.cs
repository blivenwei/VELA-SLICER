using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>set-instance-transforms</c>：替换实例 / 部件矩阵并按原版规则落床；应答 <c>{sceneValidation}</c>。载荷检查照原版 Worker〔RC2 WorkerHost.ModelEdit.cs〕：顶层只收
/// instances / volumes（数组）、drop（必填，move / rotate / none）、ownedPath（必填，合法路径）；其余检查在 <see cref="InstanceTransformEdit"/>。
/// </summary>
internal sealed class SetInstanceTransformsCommand : IWorkerCommand
{
    private const string ShapeMessage = "set-instance-transforms takes instances, volumes, drop and ownedPath.";
    private const string OwnedMessage = "set-instance-transforms ownedPath must be a new owned .3mf path.";

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("set-instance-transforms", CommandHandling.Self, "document session: instance / part transforms in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SetInstanceTransformsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (!ShapeOk(request.Payload))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", ShapeMessage);
            return true;
        }

        if (!DocumentSessionHost.IsValidPath(request.PayloadString("ownedPath")))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", OwnedMessage);
            return true;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = InstanceTransformEdit.Apply(cur, request.Payload, out string? ownedPath);
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        // 换入之前写 owned 3MF（G4）：写失败回 IoError，状态不变，写出器不留文件。
        if (DocumentSessionHost.WriteOwned(r.State!, ownedPath!, System.Threading.CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
        {
            DocumentSessionHost.Reply(request, context, "IoError", writeFailed);
            return true;
        }

        if (!session.TryCommit(cur.Revision, r.State!, out DocumentState committed))
        {
            DocumentSessionHost.DiscardOwned(written!); // 未发布：撤销登记并删文件（G4）
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written!.WriteSha(w);
            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, committed);
            w.WriteEndObject();
        });
        return true;
    }

    /// <summary>顶层键只在四者之中；instances / volumes 出现时为数组；drop 必填且为三值之一。</summary>
    private static bool ShapeOk(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool drop = false;
        foreach (JsonProperty p in payload.EnumerateObject())
        {
            switch (p.Name)
            {
                case "instances" or "volumes":
                    if (p.Value.ValueKind != JsonValueKind.Array)
                    {
                        return false;
                    }

                    break;
                case "drop":
                    drop = p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is "move" or "rotate" or "none";
                    if (!drop)
                    {
                        return false;
                    }

                    break;
                case "ownedPath":
                    break;
                case "assemble":
                    // 装配视图：可选布尔，真时只改装配矩阵。
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        return drop;
    }
}
