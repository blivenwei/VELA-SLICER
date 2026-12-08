using System;
using System.Collections.Generic;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>工程编辑请求的绑定五项（原版 <c>sessionId, authorityId, expectedNativeRevision, expectedSceneRevision, publishedSceneRevision</c>）。</summary>
internal readonly record struct ProjectEditBinding(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision, long PublishedSceneRevision)
{
    public bool Valid => SessionId != Guid.Empty && AuthorityId != Guid.Empty && ExpectedNativeRevision != ulong.MaxValue
        && ExpectedSceneRevision >= 0 && ExpectedSceneRevision < long.MaxValue && PublishedSceneRevision == ExpectedSceneRevision + 1;
}

/// <summary>工程编辑命令（project-orient 及混色 / 文字 / 涂色标注）共用件：字段逐字核对、绑定五项的读法、编辑成功后的读回应答。</summary>
internal static class ProjectEditCommandSupport
{
    /// <summary>对象恰有这些字段（名字逐字、不重复）。</summary>
    public static bool ExactFields(JsonElement value, IReadOnlyList<string> fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in value.EnumerateObject())
        {
            bool known = false;
            foreach (string f in fields)
            {
                known |= string.Equals(f, p.Name, StringComparison.Ordinal);
            }

            if (!known || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return seen.Count == fields.Count;
    }

    /// <summary>
    /// 读绑定五项（原版反序列化；类型不对时 <paramref name="typeError"/> 为字段名；应答文本由调用方先用 <see cref="ProjectContract"/> 取原版原文）。不判有效性（调用方按各自规则判）。
    /// </summary>
    public static bool TryReadBinding(JsonElement payload, out ProjectEditBinding binding, out string? typeError)
    {
        binding = default;
        if (!ProjectCommandSupport.TryGuid(payload, "sessionId", out Guid session, out typeError)
            || !ProjectCommandSupport.TryGuid(payload, "authorityId", out Guid authority, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "expectedNativeRevision", out ulong native, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "expectedSceneRevision", 0, nullable: false, out long expected, out _, out typeError)
            || !ProjectCommandSupport.TryInt64(payload, "publishedSceneRevision", 0, nullable: false, out long published, out _, out typeError))
        {
            return false;
        }

        binding = new ProjectEditBinding(session, authority, native, expected, published);
        return true;
    }

    /// <summary>绑定（编辑命令）：权威登记、会话 ID 相同、<c>nativeRevision</c> 与 <c>publishedSceneRevision</c> 都等于期望值；否则 null。</summary>
    public static ProjectAuthority? Bind(ProjectEditBinding b)
    {
        ProjectAuthority? authority = ProjectAuthorities.Bind(b.SessionId, b.AuthorityId, b.ExpectedNativeRevision);
        return authority is not null && authority.PublishedSceneRevision == b.ExpectedSceneRevision ? authority : null;
    }

    /// <summary>
    /// 编辑成功后的读回（照 WorkerHost.ProjectParameters.cs ReplyConfigured）：摘要与每块盘的有效配置；某块盘读不出时回其码与文字，data 为
    /// <c>ProjectWorkerReadbackFailed</c>（权威已在新修订号上）。超过 4 Mi 字符照 <c>Write</c> 回 Unsupported。
    /// </summary>
    public static string Configured(WorkerRequest request, ProjectAuthority authority, DocumentState state, long publishedSceneRevision)
    {
        (ulong active, ulong generation) = ProjectAuthorities.Selection(authority);
        ProjectFacts facts = authority.Facts;
        byte[] summary = ProjectSummary.Write(state, facts, active, generation);
        var plates = new List<(ulong Id, byte[] Json)>(state.Plates.Length);
        foreach (DocumentPlate plate in state.Plates)
        {
            if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out string code, out string? message) is not { } config)
            {
                return WorkerFrames.Response(request.RequestId, "result", code, message, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("authorityId", authority.Id.ToString("D"));
                    w.WriteNumber("nativeRevision", state.Revision);
                    w.WriteNumber("publishedSceneRevision", publishedSceneRevision);
                    w.WriteBoolean("readbackFailed", true);
                    w.WriteEndObject();
                });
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
            w.WriteEndObject();
        });
        return frame.Length > PresetCommandSupport.FrameBudget
            ? WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Response exceeds control frame budget.")
            : frame;
    }

    /// <summary>编辑命令释放留存作业：失败时已回 Busy "Retained TCO job release failed (&lt;命令&gt;): …"，返回 false。</summary>
    public static bool Release(WorkerRequest request, WorkerCommandContext context)
    {
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", "Retained TCO job release failed (" + request.Command + "): " + released);
            return false;
        }

        return true;
    }
}
