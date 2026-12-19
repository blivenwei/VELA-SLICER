using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 工程几何编辑与工作流命令的共用件，照应用 Worker〔WorkerHost.ModelCut.cs、WorkerHost.GeometryTools.cs、WorkerHost.LayerHeightTools.cs、WorkerHost.ProjectWorkflow.cs〕：
/// Busy → 恰好的字段 → 载荷 → 形状 → 绑定 → 释放留存作业 → 编辑 → 提交（<c>nativeRevision</c> +1、<c>publishedSceneRevision</c> 改记、工程事实换新）→ 读回
/// <c>ProjectWorkerConfigured</c>（工作流另带 <c>workflowReport</c>）。
/// </summary>
internal static class ProjectGeomEditSupport
{
    /// <summary>编辑请求的绑定五字段（原版各 <c>…Input</c> 的前五项）。</summary>
    public sealed record Binding(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision, long PublishedSceneRevision)
    {
        /// <summary>原版 <c>ModelCutProtocol.ValidBinding</c>：两个 ID 非空、native 不是 uint64 上限、0 ≤ scene &lt; int64 上限、published = scene + 1。</summary>
        public bool Valid => SessionId != Guid.Empty && AuthorityId != Guid.Empty && ExpectedNativeRevision != ulong.MaxValue
            && ExpectedSceneRevision >= 0 && ExpectedSceneRevision < long.MaxValue && PublishedSceneRevision == ExpectedSceneRevision + 1;
    }

    /// <summary>内联命令：占用长操作槽、在线程池上跑 <paramref name="work"/>（返回结果帧）、释放槽后回帧。槽在用时回 Busy（message 为 null，同原版 <c>NativeBusy</c>）。意外异常回
    /// <c>InternalError</c> 与 <c>E-WRK-PRJ-INTERNAL</c>。</summary>
    public static void Inline(WorkerRequest request, WorkerCommandContext context, Func<string> work)
    {
        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return;
        }

        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            try
            {
                frame = work();
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-WRK-PRJ-INTERNAL")));
            }
            finally
            {
                model.EndOperation();
            }

            context.Reply(frame);
        }));
    }

    /// <summary>读绑定五字段（字段类型不对时 <paramref name="typeError"/> 为字段名；应答文本由调用方先用 <see cref="ProjectContract"/> 取原版原文）。缺省字段取缺省值，同原版反序列化。</summary>
    public static Binding? ReadBinding(JsonElement payload, out string? typeError)
    {
        if (!ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid session, out typeError)
            || !ProjectCommandSupport.TryGuid(payload, "authorityId", out Guid authority, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "expectedNativeRevision", out ulong native, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "expectedSceneRevision", 0, nullable: false, out long expected, out _, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "publishedSceneRevision", 0, nullable: false, out long published, out _, out typeError))
        {
            return null;
        }

        return new Binding(session, authority, native, expected, published);
    }

    /// <summary>编辑命令的绑定：权威在登记表、会话 ID 相同、<c>nativeRevision</c> 与 <c>publishedSceneRevision</c> 都等于请求的 expected。</summary>
    public static ProjectAuthority? Bind(Binding b)
    {
        ProjectAuthority? authority = ProjectAuthorities.Bind(b.SessionId, b.AuthorityId, b.ExpectedNativeRevision);
        return authority is not null && authority.PublishedSceneRevision == b.ExpectedSceneRevision ? authority : null;
    }

    /// <summary>释放留存作业；失败时返回 Busy 结果帧，否则 null。独立运行不保留作业，为空操作。</summary>
    public static string? Release(WorkerRequest request, string command) =>
        DocumentSessionHost.ReleaseUpstreamJobs() is { } released ? Result(request, "Busy", "Retained TCO job release failed (" + command + "): " + released) : null;

    /// <summary>
    /// 原生入口核对修订号（<paramref name="conflict"/> 为该入口的原文）后跑 <paramref name="edit"/>，成功时提交再读回；返回结果帧。
    /// </summary>
    public static string Edit(WorkerRequest request, ProjectAuthority authority, Binding b, string conflict, Func<DocumentState, ProjectFacts, ProjectGeomOutcome> edit)
    {
        DocumentState current = authority.Session.Current;
        if (current.Revision != b.ExpectedNativeRevision)
        {
            return Result(request, "InvalidArgument", conflict);
        }

        ProjectGeomOutcome outcome = edit(current, authority.Facts);
        if (!outcome.Succeeded || outcome.State is not { } next)
        {
            return Result(request, outcome.Code, outcome.Message);
        }

        if (!ProjectAuthorities.TryCommitEdit(authority, b.ExpectedNativeRevision, b.ExpectedSceneRevision, b.PublishedSceneRevision, next, outcome.Facts,
                out DocumentState committed))
        {
            return Result(request, "InvalidArgument", conflict);
        }

        return Configured(request, authority, committed, b.PublishedSceneRevision, null);
    }

    /// <summary>
    /// 编辑成功后的读回：摘要、每块盘的有效配置，工作流另带 <c>workflowReport</c>（原版另核对报告绑定本次修订号，本库报告与状态一起建出，必然绑定）。某块盘读不出时回其码与文字，data 为 <c>ProjectWorkerReadbackFailed</c>。
    /// 超过 4 Mi 字符时编辑命令回 Unsupported "Response exceeds control frame budget."，工作流回 "Committed workflow metadata exceeds control frame
    /// budget." 并带 <c>ProjectWorkerReadbackFailed</c>。
    /// </summary>
    public static string Configured(WorkerRequest request, ProjectAuthority authority, DocumentState state, long publishedSceneRevision, string? workflowReport)
    {
        ProjectFacts facts = authority.Facts;
        (ulong active, ulong generation) = ProjectAuthorities.Selection(authority);
        byte[] summary = ProjectSummary.Write(state, facts, active, generation);
        var plates = new List<(ulong Id, byte[] Json)>(state.Plates.Length);
        foreach (DocumentPlate plate in state.Plates)
        {
            if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out string code, out string? message) is not { } config)
            {
                return ReadbackFailed(request, authority, state, publishedSceneRevision, code, message);
            }

            plates.Add((plate.EntityId, config.ToJson(serialized: true)));
        }

        string frame = WorkerFrames.Response(request.RequestId, "result", SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, publishedSceneRevision, state.Revision);
            w.WritePropertyName("summary");
            w.WriteRawValue(summary, skipInputValidation: true);
            w.WriteStartArray("plates");
            foreach ((ulong id, byte[] json) in plates)
            {
                w.WriteStartObject();
                w.WriteNumber("plateEntityId", id);
                w.WritePropertyName("configuration");
                w.WriteRawValue(json, skipInputValidation: true);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            if (workflowReport is not null)
            {
                w.WritePropertyName("workflowReport");
                w.WriteRawValue(workflowReport, skipInputValidation: true);
            }

            w.WriteEndObject();
        });
        if (frame.Length <= PresetCommandSupport.FrameBudget)
        {
            return frame;
        }

        return workflowReport is null
            ? Result(request, "Unsupported", "Response exceeds control frame budget.")
            : ReadbackFailed(request, authority, state, publishedSceneRevision, "Unsupported", "Committed workflow metadata exceeds control frame budget.");
    }

    private static string ReadbackFailed(WorkerRequest request, ProjectAuthority authority, DocumentState state, long publishedSceneRevision, string code, string? message) =>
        WorkerFrames.Response(request.RequestId, "result", code, message, w =>
        {
            w.WriteStartObject();
            w.WriteString("authorityId", authority.Id.ToString("D"));
            w.WriteNumber("nativeRevision", state.Revision);
            w.WriteNumber("publishedSceneRevision", publishedSceneRevision);
            w.WriteBoolean("readbackFailed", true);
            w.WriteEndObject();
        });

    /// <summary>
    /// 工作流（project-append / project-arrange）的受理与后台执行：调用方已占用长操作槽并做完受理前的检查与绑定。回 accepted 后在线程池上：核对修订号 → <paramref name="run"/>（进度帧 0..98
    /// 只增，报进度时可取消）→ 98 → 与取消同锁提交 → 读回。
    /// 发布前取消回 Cancelled 与 <paramref name="cancelled"/>。先释放槽再发结果帧。
    /// </summary>
    public static void StartWorkflow(WorkerRequest request, WorkerCommandContext context, ProjectAuthority authority, Binding b, string name, string cancelled,
        Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome> run, string conflict = WorkflowConflict)
    {
        CancellationTokenSource cts = DocumentSessionHost.BeginOperation(request.Key);
        context.Reply(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        CancellationToken cancel = cts.Token;
        DocumentSessionHost.Track(Task.Run(() =>
        {
            string frame;
            try
            {
                frame = Workflow(request, context, authority, b, name, run, conflict, cancel);
            }
            catch (OperationCanceledException)
            {
                frame = Result(request, "Cancelled", cancelled);
            }
#pragma warning disable CA1031 // 后台任务的任何意外都以错误应答结束，不让 Worker 进程崩溃（G8）
            catch (Exception e)
#pragma warning restore CA1031
            {
                frame = Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-WRK-PRJ-INTERNAL")));
            }
            finally
            {
                DocumentSessionHost.EndOperation(request.Key);
                DocumentSessionHost.Session.EndOperation();
            }

            context.Reply(frame);
        }));
    }

    /// <summary>工作流修订冲突的原文；可取消的编辑命令传各自入口的原文。</summary>
    public const string WorkflowConflict = "Project revision conflict or missing output";

    /// <summary>
    /// 可取消的工程编辑：占用长操作槽 → <paramref name="prepare"/>（受理前的检查与绑定，返回拒绝帧或编辑）→ 释放留存作业 → <see cref="StartWorkflow"/>（回
    /// accepted、后台执行、取消与发布同锁，结果不带 <c>workflowReport</c>）。
    /// 占槽之后任何一步失败都先释放槽再回帧。槽在用时回 Busy（message 为 null）。
    /// </summary>
    public static void Cancellable(WorkerRequest request, WorkerCommandContext context, string command, string cancelled, string conflict,
        Func<(string? Refusal, ProjectAuthority? Authority, Binding? Binding, Func<DocumentState, ProjectFacts, CancellationToken, ProjectGeomOutcome>? Edit)> prepare) =>
        CancellableWithProgress(request, context, command, cancelled, conflict, () =>
        {
            (string? refusal, ProjectAuthority? authority, Binding? b, Func<DocumentState, ProjectFacts, CancellationToken, ProjectGeomOutcome>? edit) = prepare();
            return (refusal, authority, b, edit is null ? null : (state, facts, progress, cancel) =>
            {
                progress(0);
                return edit(state, facts, cancel);
            });
        });

    /// <summary>同 <see cref="Cancellable"/>，编辑另收进度回调（<c>project-decal-edit</c> 报派生阶段）。回调把百分比夹到 0..98、只发比上次大的，可从多个线程来；它不抛取消（取消由编辑自己的检查点抛出）。</summary>
    public static void CancellableWithProgress(WorkerRequest request, WorkerCommandContext context, string command, string cancelled, string conflict,
        Func<(string? Refusal, ProjectAuthority? Authority, Binding? Binding, Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome>? Edit)> prepare)
    {
        DocumentSession model = DocumentSessionHost.Session;
        if (!model.TryBeginEdit())
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return;
        }

        string? refused;
        ProjectAuthority? authority = null;
        Binding? b = null;
        Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome>? edit = null;
        try
        {
            (refused, authority, b, edit) = prepare();
            refused ??= authority is null || b is null || edit is null ? Result(request, "InternalError", MessageTable.Format("E-WRK-PRJ-INTERNAL")) : Release(request, command);
        }
#pragma warning disable CA1031 // 任何意外都以错误应答结束（G8）
        catch (Exception e)
#pragma warning restore CA1031
        {
            refused = Result(request, SlicerNet.Core.MemoryCheck.Code(e, "InternalError"), SlicerNet.Core.MemoryCheck.Text(e, MessageTable.Format("E-WRK-PRJ-INTERNAL")));
        }

        if (refused is not null)
        {
            model.EndOperation();
            context.Reply(refused);
            return;
        }

        StartWorkflow(request, context, authority!, b!, command, cancelled, (state, facts, progress, cancel) =>
        {
            // 工作流的进度回调报进度时查取消、不加锁；编辑可能从并行派生的多个线程报阶段，所以加锁，且在这里吞掉它抛的取消，
            // 取消由编辑自己的检查点与下面的检查抛出（不让 OperationCanceledException 从 Parallel.For 里以 AggregateException 冒出）。
            object gate = new();
            void Report(int percent)
            {
                lock (gate)
                {
                    try
                    {
                        progress(percent);
                    }
                    catch (OperationCanceledException)
                    {
                        // 见上。
                    }
                }
            }

            ProjectGeomOutcome outcome = edit!(state, facts, Report, cancel);
            cancel.ThrowIfCancellationRequested();
            return outcome;
        }, conflict);
    }

    private static string Workflow(WorkerRequest request, WorkerCommandContext context, ProjectAuthority authority, Binding b, string name,
        Func<DocumentState, ProjectFacts, Action<int>, CancellationToken, ProjectGeomOutcome> run, string Conflict, CancellationToken cancel)
    {
        DocumentState current = authority.Session.Current;
        if (current.Revision != b.ExpectedNativeRevision)
        {
            return Result(request, "InvalidArgument", Conflict);
        }

        // 夹到 0..98，只发比上次大的；每次报进度时查取消。
        int last = -1;
        void Progress(int percent)
        {
            percent = Math.Clamp(percent, 0, 98);
            if (percent > last)
            {
                last = percent;
                context.Reply(ModelPlateOpCommand.ProgressFrame(request, name, percent));
            }

            cancel.ThrowIfCancellationRequested();
        }

        ProjectGeomOutcome outcome = run(current, authority.Facts, Progress, cancel);
        if (!outcome.Succeeded || outcome.State is not { } next)
        {
            return Result(request, outcome.Code, outcome.Message);
        }

        Progress(98);
        DocumentState committed = current;
        bool? published = DocumentSessionHost.TryPublish(request.Key, () =>
            ProjectAuthorities.TryCommitEdit(authority, b.ExpectedNativeRevision, b.ExpectedSceneRevision, b.PublishedSceneRevision, next, outcome.Facts, out committed));
        if (published is null)
        {
            throw new OperationCanceledException(cancel);
        }

        return published == false
            ? Result(request, "InvalidArgument", Conflict)
            : Configured(request, authority, committed, b.PublishedSceneRevision, outcome.WorkflowReport);
    }

    /// <summary>对象恰有这些字段（名字逐字、不重复）。</summary>
    public static bool ExactFields(JsonElement value, string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in value.EnumerateObject())
        {
            if (Array.IndexOf(fields, p.Name) < 0 || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return seen.Count == fields.Length;
    }

    /// <summary>可空 uint64（原版 <c>ulong?</c>）：缺省或 null 为 null；不是数字（或数字字符串）时返回 false。</summary>
    public static bool TryNullableUInt64(JsonElement payload, string name, out ulong? value, out string? bad)
    {
        value = null;
        bad = null;
        if (ProjectCommandSupport.Find(payload, name) is not { } e || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (!ProjectCommandSupport.TryUInt64(payload, name, out ulong v, out bad))
        {
            return false;
        }

        value = v;
        return true;
    }

    /// <summary>可空 bool（原版 <c>bool?</c>）：缺省或 null 为 null；不是布尔时返回 false。</summary>
    public static bool TryNullableBool(JsonElement payload, string name, out bool? value, out string? bad)
    {
        value = null;
        bad = null;
        if (ProjectCommandSupport.Find(payload, name) is not { } e || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (e.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = e.ValueKind == JsonValueKind.True;
            return true;
        }

        bad = name;
        return false;
    }

    /// <summary>double 字段（原版 <c>double</c>，Web 选项可读数字字符串）：缺省为 0；不是数字时返回 false。</summary>
    public static bool TryDouble(JsonElement payload, string name, out double value, out string? bad)
    {
        value = 0;
        bad = null;
        if (ProjectCommandSupport.Find(payload, name) is not { } e)
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.Number ? e.TryGetDouble(out value)
            : e.ValueKind == JsonValueKind.String && double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        bad = name;
        return false;
    }

    /// <summary>JsonElement 字段：缺省时 <see cref="JsonValueKind.Undefined"/>（同原版 <c>default(JsonElement)</c>）。</summary>
    public static JsonElement Element(JsonElement payload, string name) => ProjectCommandSupport.Find(payload, name) ?? default;

    public static string Result(WorkerRequest request, string code, string? message) => WorkerFrames.Response(request.RequestId, "result", code, message);
}
