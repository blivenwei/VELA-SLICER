using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-paint-preview</c> 与 <c>project-paint-commit</c>：工程涂色标注〔WorkerHost.PaintAnnotation.cs HandleProjectAnnotation；RC2
/// project_annotation.inc〕。内联，次序与文字照原版：Busy → 字段恰为七个 → 类型 →
/// 绑定与输入（提交 <c>publishedSceneRevision</c> = 期望 + 1、<c>stroke</c> 为 null；预览 = 期望、<c>stroke</c> 为对象）→ 绑定对得上 → 提交才释放留存作业 → 原生请求 ≤ 1 MiB →
/// 原生（<see cref="ProjectAnnotation.Run"/>）。
/// 预览不改权威、写出增量，回 Success 无 data；提交 +1，读回 <c>ProjectWorkerConfigured</c>。
/// </summary>
internal sealed class ProjectPaintAnnotationCommand(string command, bool commit) : IWorkerCommand
{
    /// <summary>可选的扩展字段（D-PNT-004）：预览从哪里接着画、这一下的编号；提交哪一下。给了它们就不读 <c>paintPath</c>。</summary>
    private readonly string[] stepFields = [.. Fields, .. commit ? (string[])["step"] : ["basis", "step"]];

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "paintPath", "stroke"];

    public WorkerCommandCapability Capability { get; } = ProjectCommandSupport.Capability(command, commit
        ? "publishes the paint annotations of a SliceCore project authority"
        : "previews one paint stroke on a SliceCore project authority (read-only, writes the stroke delta)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPaintAnnotationCommand("project-paint-preview", false));

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context))
        {
            return true;
        }

        JsonElement p = request.Payload;
        bool stepped = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("step", out _);
        if (!ProjectEditCommandSupport.ExactFields(p, stepped ? stepFields : Fields))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Project annotation requires exact authority binding and paint input.");
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.AnnotationInput))
        {
            return true;
        }

        if (!ProjectEditCommandSupport.TryReadBinding(p, out ProjectEditBinding b, out string? bad)
            || !ProjectCommandSupport.TryString(p, "paintPath", out string? paintPath, out bad)
            || !TryStep(p, stepped, out string? basis, out string? step, out bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        JsonElement? stroke = p.GetProperty("stroke") is { ValueKind: not JsonValueKind.Null } s ? s : null;
        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || b.ExpectedNativeRevision == ulong.MaxValue
            || b.ExpectedSceneRevision < 0 || b.ExpectedSceneRevision == long.MaxValue
            || b.PublishedSceneRevision != b.ExpectedSceneRevision + (commit ? 1 : 0)
            || (stepped ? paintPath is not null || step is not { Length: > 0 and <= 64 } || (!commit && basis is null)
                : !ProjectCommandSupport.ValidPath(paintPath) || !Path.IsPathFullyQualified(paintPath!))
            || (commit && stroke is not null) || (!commit && stroke is not { ValueKind: JsonValueKind.Object }))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Invalid project annotation binding or input.");
            return true;
        }

        if (stroke is { } edit && (!edit.TryGetProperty("delta", out JsonElement delta) || delta.ValueKind != JsonValueKind.String
            || !ProjectCommandSupport.ValidPath(delta.GetString()) || !Path.IsPathFullyQualified(delta.GetString()!)
            || ProjectAuthorities.IsProtectedInput(delta.GetString()!)))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Invalid or protected annotation delta output.");
            return true;
        }

        if (ProjectEditCommandSupport.Bind(b) is not { } authority)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Unknown annotation authority or revision.");
            return true;
        }

        if (commit && !ProjectEditCommandSupport.Release(request, context))
        {
            return true;
        }

        if (NativeRequestBytes(paintPath ?? string.Empty, stroke) > 1024 * 1024)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Annotation request exceeds UTF-8 byte limit.");
            return true;
        }

        DocumentState current = authority.Session.Current;
        if (current.Revision != b.ExpectedNativeRevision)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Project annotation revision conflict");
            return true;
        }

        DocumentState? next = !stepped ? ProjectAnnotation.Run(current, authority.Facts, paintPath!, stroke, commit, out string code, out string? message)
            : commit ? ProjectAnnotation.Candidate(authority, current, step!, out code, out message)
            : ProjectAnnotation.Preview(authority, current, stroke!.Value, basis!, step!, out code, out message) ? current : null;
        if (next is null)
        {
            ProjectCommandSupport.Reply(request, context, code, message);
            return true;
        }

        if (!commit)
        {
            ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null);
            return true;
        }

        if (!ProjectAuthorities.TryCommitEdit(authority, b.ExpectedNativeRevision, b.ExpectedSceneRevision, b.PublishedSceneRevision, next, out DocumentState committed))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Project annotation revision conflict");
            return true;
        }

        if (stepped)
        {
            ProjectAnnotation.Committed(authority, step!, committed);
        }

        context.Reply(ProjectEditCommandSupport.Configured(request, authority, committed, b.PublishedSceneRevision));
        return true;
    }

    private static bool TryStep(JsonElement p, bool stepped, out string? basis, out string? step, out string? bad)
    {
        basis = step = bad = null;
        return !stepped || (ProjectCommandSupport.TryString(p, "step", out step, out bad) && (!p.TryGetProperty("basis", out _) || ProjectCommandSupport.TryString(p, "basis", out basis, out bad)));
    }

    /// <summary>原版交给原生的请求 <c>{paintPath, stroke}</c> / <c>{paintPath}</c> 的 UTF-8 字节数（System.Text.Json 缺省转义）。</summary>
    private static int NativeRequestBytes(string paintPath, JsonElement? stroke)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("paintPath", paintPath);
            if (stroke is { } s)
            {
                w.WritePropertyName("stroke");
                s.WriteTo(w);
            }

            w.WriteEndObject();
        }

        return buffer.WrittenCount;
    }
}
