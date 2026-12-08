using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-mixed-filament-edit</c>：改工程的混色配方（upsert / remap / delete / synchronize），<c>nativeRevision</c> +1。内联，次序与文字照应用
/// Worker〔WorkerHost.MixedFilament.cs；RC2 mixed_filament.inc〕：
/// Busy → 载荷 ≤ 262144 字节、字段恰为六个 → 类型 → 绑定五项 → 释放留存作业 → 原生（<see cref="MixedFilamentEdit.ProjectApply"/>）→ 提交（会话与工程事实一起换）→ 读回。
/// </summary>
internal sealed class ProjectMixedFilamentEditCommand : IWorkerCommand
{
    private const string Command = "project-mixed-filament-edit";

    /// <summary>原版 <c>MixedFilamentProtocol.MaximumBytes</c>。</summary>
    private const int MaximumBytes = 262144;

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "edit"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "edits mixed filament recipes of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectMixedFilamentEditCommand());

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
        if (p.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(p.GetRawText()) > MaximumBytes || !ProjectEditCommandSupport.ExactFields(p, Fields))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Mixed project edit requires exact authority binding and edit.");
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.MixedFilamentInput))
        {
            return true;
        }

        if (!ProjectEditCommandSupport.TryReadBinding(p, out ProjectEditBinding b, out string? bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        // 原版在同一反序列化里收 edit（契约收不下回 InvalidArgument 带 JsonException 原文，已由 ProjectContract.MixedFilamentInput 先回）。
        if (ContractEdit(p.GetProperty("edit")) is not { } edit)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText("edit"));
            return true;
        }

        if (!b.Valid || ProjectEditCommandSupport.Bind(b) is not { } authority)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Unknown mixed project authority, session or revisions.");
            return true;
        }

        if (!ProjectEditCommandSupport.Release(request, context))
        {
            return true;
        }

        const string Conflict = "Project revision conflict or missing output";
        DocumentState current = authority.Session.Current;
        if (current.Revision != b.ExpectedNativeRevision)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", Conflict);
            return true;
        }

        if (MixedFilamentEdit.ProjectApply(current, authority.Facts, edit, PresetCommandSupport.Library(context),
                ProjectConfigEditSupport.FlushDataDir(context), out ProjectFacts? facts, out string code, out string? message) is not { } next)
        {
            ProjectCommandSupport.Reply(request, context, code, message);
            return true;
        }

        if (!ProjectAuthorities.TryCommitEdit(authority, b.ExpectedNativeRevision, b.ExpectedSceneRevision, b.PublishedSceneRevision, next, facts, out DocumentState committed))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", Conflict);
            return true;
        }

        context.Reply(ProjectEditCommandSupport.Configured(request, authority, committed, b.PublishedSceneRevision));
        return true;
    }

    // ---- 契约往返 ----

    /// <summary>
    /// 原版先把载荷反序列化成 <c>ProjectMixedFilamentInput</c>，再把 <c>edit</c> 按 Web 缺省（camelCase、写 null）序列化后交原生：键不分大小写，同名键逐个反序列化、后者为准，未知键丢掉，
    /// 缺的字段取记录缺省（<c>uiMode</c> 0、<c>minimumMixPercent</c> 10 等）。契约收不下的值（原版反序列化抛 JsonException）返回 null。
    /// </summary>
    internal static JsonElement? ContractEdit(JsonElement edit)
    {
        if (edit.ValueKind == JsonValueKind.Null)
        {
            return edit;
        }

        var buffer = new System.IO.MemoryStream();
        try
        {
            using var w = new Utf8JsonWriter(buffer);
            WriteEdit(w, edit);
        }
        catch (FormatException)
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary><c>MixedFilamentEdit</c>（位置记录：operation、recipe、stableId、targetColor、minimumMixPercent、sourceAssignments、synchronization）。</summary>
    private static void WriteEdit(Utf8JsonWriter w, JsonElement e)
    {
        RequireObject(e);
        w.WriteStartObject();
        w.WriteString("operation", Last(e, "operation", Str, null));
        WriteObject(w, "recipe", e, WriteRecipe);
        w.WriteNumber("stableId", Last(e, "stableId", U64, 0UL));
        w.WriteString("targetColor", Last(e, "targetColor", Str, null));
        w.WriteNumber("minimumMixPercent", Last(e, "minimumMixPercent", I32, 10));
        WriteObject(w, "sourceAssignments", e, WriteIntMap);
        WriteObject(w, "synchronization", e, WriteSync);
        w.WriteEndObject();
    }

    /// <summary><c>MixedFilamentRecipe</c> 的全部属性，按声明次序，缺的取记录缺省；字符串属性收 null、照写 null。</summary>
    private static void WriteRecipe(Utf8JsonWriter w, JsonElement r)
    {
        RequireObject(r);
        w.WriteStartObject();
        w.WriteNumber("stableId", Last(r, "stableId", U64, 0UL));
        w.WriteNumber("virtualId", Last(r, "virtualId", I32, 0));
        w.WriteNumber("uiMode", Last(r, "uiMode", I32, 0));
        w.WriteNumber("componentA", Last(r, "componentA", I32, 1));
        w.WriteNumber("componentB", Last(r, "componentB", I32, 2));
        w.WriteNumber("ratioA", Last(r, "ratioA", I32, 1));
        w.WriteNumber("ratioB", Last(r, "ratioB", I32, 1));
        w.WriteNumber("mixBPercent", Last(r, "mixBPercent", I32, 50));
        w.WriteString("manualPattern", Last(r, "manualPattern", Str, ""));
        w.WriteString("gradientComponentIds", Last(r, "gradientComponentIds", Str, ""));
        w.WriteString("gradientComponentWeights", Last(r, "gradientComponentWeights", Str, ""));
        w.WriteNumber("distributionMode", Last(r, "distributionMode", I32, 2));
        w.WriteNumber("localZMaxSublayers", Last(r, "localZMaxSublayers", I32, 0));
        w.WriteBoolean("gradientEnabled", Last(r, "gradientEnabled", Bool, false));
        w.WriteNumber("gradientStart", Last(r, "gradientStart", F64, 0.8));
        w.WriteNumber("gradientEnd", Last(r, "gradientEnd", F64, 0.2));
        w.WriteNumber("componentASurfaceOffset", Last(r, "componentASurfaceOffset", F64, 0.0));
        w.WriteNumber("componentBSurfaceOffset", Last(r, "componentBSurfaceOffset", F64, 0.0));
        w.WriteBoolean("enabled", Last(r, "enabled", Bool, true));
        w.WriteBoolean("deleted", Last(r, "deleted", Bool, false));
        w.WriteBoolean("custom", Last(r, "custom", Bool, true));
        w.WriteBoolean("originAuto", Last(r, "originAuto", Bool, false));
        w.WriteBoolean("pointillismAllFilaments", Last(r, "pointillismAllFilaments", Bool, false));
        w.WriteString("displayColor", Last(r, "displayColor", Str, ""));
        w.WriteEndObject();
    }

    /// <summary><c>MixedFilamentSynchronization</c>（位置记录：presets、colors、definitions、assignments）。</summary>
    private static void WriteSync(Utf8JsonWriter w, JsonElement s)
    {
        RequireObject(s);
        w.WriteStartObject();
        WriteObject(w, "presets", s, WriteTexts);
        WriteObject(w, "colors", s, WriteTexts);
        w.WriteString("definitions", Last(s, "definitions", Str, null));
        WriteObject(w, "assignments", s, WriteIntMap);
        w.WriteEndObject();
    }

    /// <summary>引用类型属性：每个同名键都须收得下（null 或 <paramref name="write"/> 能写），后者为准；没有为 null。</summary>
    private static void WriteObject(Utf8JsonWriter w, string name, JsonElement o, Action<Utf8JsonWriter, JsonElement> write)
    {
        JsonElement? last = null;
        foreach (JsonProperty p in o.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind != JsonValueKind.Null)
                {
                    using var scratch = new Utf8JsonWriter(System.IO.Stream.Null);
                    write(scratch, p.Value);
                }

                last = p.Value;
            }
        }

        w.WritePropertyName(name);
        if (last is not { ValueKind: not JsonValueKind.Null } v)
        {
            w.WriteNullValue();
        }
        else
        {
            write(w, v);
        }
    }

    /// <summary>值属性：每个同名键都转换（收不下即失败），取最后一个；没有为缺省。</summary>
    private static T Last<T>(JsonElement o, string name, Func<JsonElement, T> convert, T fallback)
    {
        T value = fallback;
        foreach (JsonProperty p in o.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = convert(p.Value);
            }
        }

        return value;
    }

    private static void RequireObject(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException();
        }
    }

    // 值类型：数也收数字串（Web 缺省 AllowReadingFromString，串内不许空白），不收 null；字符串收 null。收不下抛 FormatException。
    private static string NumberText(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number ? e.GetRawText() : e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new FormatException();

    private static int I32(JsonElement e) =>
        int.TryParse(NumberText(e), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x) ? x : throw new FormatException();

    private static ulong U64(JsonElement e) =>
        ulong.TryParse(NumberText(e), NumberStyles.None, CultureInfo.InvariantCulture, out ulong x) ? x : throw new FormatException();

    private static double F64(JsonElement e) =>
        double.TryParse(NumberText(e), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out double x) && double.IsFinite(x) ? x : throw new FormatException();

    private static bool Bool(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : throw new FormatException();

    private static string? Str(JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? e.GetString() : e.ValueKind == JsonValueKind.Null ? null : throw new FormatException();

    private static void WriteTexts(Utf8JsonWriter w, JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException();
        }

        w.WriteStartArray();
        foreach (JsonElement item in v.EnumerateArray())
        {
            w.WriteStringValue(Str(item));
        }

        w.WriteEndArray();
    }

    /// <summary><c>Dictionary&lt;int, int&gt;</c>：键为整数串，值为整数（不收 null）；同键后者覆盖、位置取首次出现。</summary>
    private static void WriteIntMap(Utf8JsonWriter w, JsonElement v)
    {
        RequireObject(v);
        var map = new Dictionary<int, int>();
        var order = new List<int>();
        foreach (JsonProperty p in v.EnumerateObject())
        {
            if (!int.TryParse(p.Name, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int key))
            {
                throw new FormatException();
            }

            if (!map.ContainsKey(key))
            {
                order.Add(key);
            }

            map[key] = I32(p.Value);
        }

        w.WriteStartObject();
        foreach (int key in order)
        {
            w.WriteNumber(key.ToString(CultureInfo.InvariantCulture), map[key]);
        }

        w.WriteEndObject();
    }
}
