using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 会话涂色命令 <c>paint-export</c> / <c>paint-import</c> / <c>paint-render</c> / <c>paint-stroke</c> /
/// <c>paint-remap</c>：导出、导入（整模型替换或单部件增量）、视口叠加层、笔刷与填充（<see cref="PaintStroke"/>）、改耗材槽后的多色重映射。
/// 检查次序照原版 Worker〔RC2 WorkerHost.Paint.cs〕；导入只改会话状态、不写 owned 3MF（同原版：只改内存模型），之后的切片与保存另带应用的涂色文件。
/// </summary>
internal sealed class PaintCommand(string command) : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(command, CommandHandling.Self, command switch
        {
            "paint-export" => "document session: exports SliceCore's session paint (orca-paint/1)",
            "paint-import" => "document session: replaces SliceCore's session paint (orca-paint/1, orca-paint-delta/1)",
            "paint-stroke" => "document session: brush, fill, height range or clear on SliceCore's session paint",
            "paint-remap" => "document session: remaps color paint states after a filament slot change",
            _ => "document session: paint overlay of a model part from SliceCore's session",
        });

    [ModuleInitializer]
    internal static void Register()
    {
        WorkerCommandRegistry.Add(new PaintCommand("paint-export"));
        WorkerCommandRegistry.Add(new PaintCommand("paint-import"));
        WorkerCommandRegistry.Add(new PaintCommand("paint-render"));
        WorkerCommandRegistry.Add(new PaintCommand("paint-stroke"));
        WorkerCommandRegistry.Add(new PaintCommand("paint-remap"));
    }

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

        try
        {
            switch (command)
            {
                case "paint-export":
                    Export(request, context);
                    break;
                case "paint-import":
                    Import(request, context);
                    break;
                case "paint-stroke":
                    Stroke(request, context);
                    break;
                case "paint-remap":
                    Remap(request, context);
                    break;
                default:
                    Render(request, context);
                    break;
            }
        }
        catch (PaintException e)
        {
            DocumentSessionHost.Reply(request, context, e.Code, e.Message);
        }
        catch (MixedFilamentException e)
        {
            // 原版材料数读混色定义时抛出，由 with_context 回 InternalError。
            DocumentSessionHost.Reply(request, context, "InternalError", e.Message);
        }

        return true;
    }

    private static void Export(WorkerRequest request, WorkerCommandContext context)
    {
        string? output = Output(request, "outputPath");
        int? o = Index(request, "objectIndex", -1);
        int? v = Index(request, "volumeIndex", -1);
        if (output is null || o is null || v is null)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-export needs an absolute outputPath and integer indices.");
            return;
        }

        // 可选 effective：只供显示的有效多色涂色；缺省 false，导出与之前逐字节相同。
        bool effective = false;
        if (request.HasPayload("effective", out JsonElement e))
        {
            if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-export effective must be true or false.");
                return;
            }

            effective = e.GetBoolean();
        }

        // 可选 digest：整模型涂色的摘要（本库扩展，PaintEdit.Digest），只与整模型（两个下标都为 -1）、非 effective 同用。
        bool digest = false;
        if (request.HasPayload("digest", out JsonElement d))
        {
            if (d.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || (d.GetBoolean() && (effective || o.Value >= 0 || v.Value >= 0)))
            {
                DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-export digest must be true or false and only for the whole model.");
                return;
            }

            digest = d.GetBoolean();
        }

        Write(output, digest ? PaintEdit.Digest(DocumentSessionHost.Session.Current) : PaintEdit.Export(DocumentSessionHost.Session.Current, o.Value, v.Value, effective));
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => OutputPath(w, "outputPath", output));
    }

    private static void Render(WorkerRequest request, WorkerCommandContext context)
    {
        string? output = Output(request, "outputPath");
        int? o = Index(request, "objectIndex", -1);
        int? v = Index(request, "volumeIndex", -1);
        if (output is null || o is null or < 0 || v is null or < 0)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-render needs an absolute outputPath and object/volume indices.");
            return;
        }

        Write(output, PaintRender.Overlay(DocumentSessionHost.Session.Current, o.Value, v.Value));
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => OutputPath(w, "outputPath", output));
    }

    private static void Import(WorkerRequest request, WorkerCommandContext context)
    {
        string? path = request.HasPayload("path", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        if (!DocumentSessionHost.IsValidPath(path) || !Path.IsPathFullyQualified(path!))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-import needs an absolute path.");
            return;
        }

        // 同原版：留存作业在改输入之前释放。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        DocumentState next;
        using (JsonDocument json = PaintEdit.Read(Path.GetFullPath(path!)))
        {
            next = PaintEdit.Import(cur, json.RootElement, MixedFilamentEdit.MaterialCount(cur.MixConfig));
        }

        if (!ReferenceEquals(next, cur) && !session.TryCommit(cur.Revision, next, out _))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null);
    }

    private static void Stroke(WorkerRequest request, WorkerCommandContext context)
    {
        string? render = request.HasPayload("renderPath", out _) ? Output(request, "renderPath") : string.Empty;
        if (render is null || !request.HasPayload("stroke", out JsonElement stroke) || stroke.ValueKind != JsonValueKind.Object
            || !stroke.TryGetProperty("object", out JsonElement so) || so.ValueKind != JsonValueKind.Number || !so.TryGetInt32(out int o) || o < 0
            || !stroke.TryGetProperty("volume", out JsonElement sv) || sv.ValueKind != JsonValueKind.Number || !sv.TryGetInt32(out int v) || v < 0)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-stroke needs a stroke with object/volume; renderPath must be absolute.");
            return;
        }

        if (stroke.TryGetProperty("delta", out JsonElement d) && (d.ValueKind != JsonValueKind.String || DocumentSessionHost.IsOwnedPath(d.GetString()!)))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-stroke delta cannot replace an owned source input.");
            return;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        PaintStrokeResult result = PaintStroke.Apply(cur, stroke, MixedFilamentEdit.MaterialCount(cur.MixConfig));
        if (!ReferenceEquals(result.State, cur) && !session.TryCommit(cur.Revision, result.State, out _))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return;
        }

        // 同原版：增量在换入之后写；叠加层在涂色成功之后另行生成，失败时涂色已生效。
        if (result.Delta is { } delta)
        {
            PaintStroke.WriteDelta(result.DeltaPath!, delta);
        }

        if (render.Length == 0)
        {
            DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null);
            return;
        }

        Write(render, PaintRender.Overlay(result.State, o, v));
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => OutputPath(w, "renderPath", render));
    }

    private static void Remap(WorkerRequest request, WorkerCommandContext context)
    {
        if (!request.HasPayload("origins", out JsonElement origins) || origins.ValueKind != JsonValueKind.Array)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "paint-remap needs origins.");
            return;
        }

        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        DocumentState next;
        using (JsonDocument json = JsonDocument.Parse("{\"origins\":" + origins.GetRawText() + "}"))
        {
            next = PaintStroke.Remap(cur, json.RootElement, PaintStroke.SlotCount(cur.Config), MixedFilamentEdit.MaterialCount(cur.MixConfig));
        }

        if (!ReferenceEquals(next, cur) && !session.TryCommit(cur.Revision, next, out _))
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null);
    }

    /// <summary>输出路径字段〔HandlePaintRequest Output〕：合法的绝对路径，规范化后返回；否则 null。</summary>
    private static string? Output(WorkerRequest request, string name)
    {
        if (!request.HasPayload(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? text = value.GetString();
        if (!DocumentSessionHost.IsValidPath(text) || !Path.IsPathFullyQualified(text!))
        {
            return null;
        }

        try
        {
            // 不得指向已登记工程权威的自有副本〔照 RC2 WorkerHost.Paint.cs !ProtectedInput〕。
            string full = Path.GetFullPath(text!);
            return SlicerNet.Core.Session.ProjectAuthorities.IsProtectedInput(full) ? null : full;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>下标字段〔HandlePaintRequest Index〕：缺省取 <paramref name="fallback"/>，32 位整数取其值，其余为 null。</summary>
    private static int? Index(WorkerRequest request, string name, int fallback)
    {
        if (!request.HasPayload(name, out JsonElement value))
        {
            return fallback;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int i) ? i : null;
    }

    private static void Write(string path, byte[] bytes)
    {
        try
        {
            File.WriteAllBytes(path, bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PaintException("Paint output cannot be written") { Code = "IoError" };
        }
    }

    private static void OutputPath(Utf8JsonWriter w, string name, string path)
    {
        w.WriteStartObject();
        w.WriteString(name, path);
        w.WriteEndObject();
    }
}
