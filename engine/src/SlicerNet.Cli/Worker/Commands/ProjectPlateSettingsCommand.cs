using System;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-plate-settings</c>：工程里一块盘的设置（名字与六个盘键）。照应用 Worker〔WorkerHost.PlateSettings.cs〕与原生〔RC2 project_state.inc
/// <c>orca_set_project_plate_config_json</c>〕，编辑见 <see cref="ProjectConfigEdit.PlateSettings"/>。
/// </summary>
internal sealed class ProjectPlateSettingsCommand : IWorkerCommand
{
    private const string Command = "project-plate-settings";

    /// <summary>原版 <c>PlateSettingsProtocol.Keys</c>。</summary>
    private static readonly string[] PlateKeys = ["curr_bed_type", "print_sequence", "spiral_mode", "first_layer_print_sequence", "other_layers_print_sequence",
        "other_layers_print_sequence_nums"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "edits one plate's settings of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPlateSettingsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectConfigEditSupport.Run(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (ProjectContract.PlateConfigurationInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectConfigEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "plateEntityId", out ulong plate, out typeError))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        JsonElement settings = ProjectConfigEditSupport.Element(payload, "settings");
        if (b.SessionId == Guid.Empty || b.AuthorityId == Guid.Empty || plate == 0 || b.ExpectedSceneRevision < 0 || b.ExpectedSceneRevision == long.MaxValue
            || b.PublishedSceneRevision != b.ExpectedSceneRevision + 1 || !ValidSettings(settings))
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", "Plate settings need a valid binding, plate, name and serialized configuration patch.");
        }

        if (ProjectConfigEditSupport.Bind(b) is not { } authority)
        {
            return ProjectConfigEditSupport.Result(request, "InvalidArgument", ProjectConfigEditSupport.UnknownEditAuthority);
        }

        int bytes = Encoding.UTF8.GetByteCount(settings.GetRawText());
        return ProjectConfigEditSupport.Release(request, Command)
            ?? ProjectConfigEditSupport.Edit(request, authority, b, (state, facts) => ProjectConfigEdit.PlateSettings(state, facts, plate, settings, bytes));
    }

    /// <summary>照原版 WorkerHost.PlateSettings.cs：对象，只有 <c>name</c>、<c>config</c>；<c>name</c> 为不含 NUL、至多 255 字节的串；<c>config</c> 合
    /// <c>PlateSettingsProtocol.ValidPatch</c>（对象、键不重复且都是盘键、值为 null 或不含 NUL、至多 65536 个字符的串）。</summary>
    private static bool ValidSettings(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty p in settings.EnumerateObject())
        {
            if (p.Name is not ("name" or "config"))
            {
                return false;
            }
        }

        if (!settings.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } text || text.Contains('\0', StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(text) > 255
            || !settings.TryGetProperty("config", out JsonElement config) || config.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in config.EnumerateObject())
        {
            if (!seen.Add(p.Name) || Array.IndexOf(PlateKeys, p.Name) < 0)
            {
                return false;
            }

            if (p.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: <= 65536 } s || s.Contains('\0', StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
