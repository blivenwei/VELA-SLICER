using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary><c>select-presets</c>：按预设重新组合会话配置，全有或全无；无 data。组合与各步检查在 <see cref="PresetSelection"/>；本处读请求、释放留存作业、提交。显式 JSON null 当作未给。</summary>
internal sealed class SelectPresetsCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("select-presets", CommandHandling.Self, "document session: composes SliceCore's session configuration from presets");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new SelectPresetsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (request.Payload.ValueKind != JsonValueKind.Object)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "Invalid or incompatible request.");
            return true;
        }

        // 占住会话的长操作位直到应答：选择期间导入等长操作回 Busy，不与选择交错。
        DocumentSession session = DocumentSessionHost.Session;
        if (!session.TryBeginEdit())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        bool scheduled = false;
        try
        {
            if (session.Current.Mode == DocumentMode.Project)
            {
                DocumentSessionHost.Reply(request, context, "Unsupported", "select-presets is a model-mode command.");
                return true;
            }

            // 同原版：留存作业在选择之前释放，被拒的选择同样释放。
            if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
            {
                DocumentSessionHost.Reply(request, context, "Busy", failed);
                return true;
            }

            string requestJson = request.Payload.GetRawText();
            PresetCommandSupport.RunAndReply(request, context, () =>
            {
                try
                {
                    return Run(request, context, requestJson);
                }
                finally
                {
                    session.EndOperation();
                }
            });
            scheduled = true;
            return true;
        }
        finally
        {
            if (!scheduled)
            {
                session.EndOperation();
            }
        }
    }

    private static string Run(WorkerRequest request, WorkerCommandContext context, string requestJson)
    {
        if (PresetCommandSupport.Library(context) is not { } library)
        {
            return DocumentSessionHost.Result(request, "ConfigurationInvalid", PresetCommandSupport.NoResources);
        }

        if (Parse(request.Payload, out string? error) is not { } selection)
        {
            return DocumentSessionHost.Result(request, "ConfigurationInvalid", error);
        }

        VendorPresets vendor;
        try
        {
            vendor = library.Vendor(selection.Vendor);
        }
        catch (PresetLibraryException e)
        {
            return DocumentSessionHost.Result(request, "ConfigurationInvalid", e.Message);
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome outcome = PresetSelection.Select(cur, selection, requestJson, vendor, SessionResources.FlushDataDir);
        if (outcome.State is not { } next)
        {
            return DocumentSessionHost.Result(request, outcome.ErrorCode, outcome.Message);
        }

        // 选择期间会话被别的命令改过时不覆盖（CAS），回 Busy。
        if (!session.TryCommit(cur.Revision, next, out _))
        {
            return DocumentSessionHost.Result(request, "Busy", DocumentSessionHost.BusyMessage);
        }

        return DocumentSessionHost.Result(request, SessionOutcome.Success, null);
    }

    /// <summary>读请求；类型不对时 null 与原版风格的消息。</summary>
    private static PresetSelectionRequest? Parse(JsonElement p, out string? error)
    {
        error = null;
        string vendor = "Snapmaker";
        if (Present(p, "vendor") is { } v)
        {
            if (v.ValueKind != JsonValueKind.String)
            {
                error = "vendor must be a string";
                return null;
            }

            vendor = v.GetString()!;
        }

        string? printer = RequiredString(p, "printer", ref error);
        string? process = RequiredString(p, "process", ref error);
        if (printer is null || process is null)
        {
            return null;
        }

        if (Present(p, "filaments") is not { ValueKind: JsonValueKind.Array } fs)
        {
            error = "filaments must be an array of strings";
            return null;
        }

        var filaments = new List<string>();
        foreach (JsonElement f in fs.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.String)
            {
                error = "filaments must be an array of strings";
                return null;
            }

            filaments.Add(f.GetString()!);
        }

        if (!Ints(p, "filamentMaps", out List<int>? maps, ref error) || !Ints(p, "filamentVolumeMaps", out List<int>? volumes, ref error)
            || !Ints(p, "filamentSlotOrigins", out List<int>? origins, ref error)
            || !Bool(p, "processFollowsNozzle", out bool follows, ref error) || !Bool(p, "nozzleFilamentEnabled", out bool nozzleFilament, ref error)
            || !Overrides(p, "printerOverrides", out Dictionary<string, string>? printerOverrides, ref error)
            || !Overrides(p, "processOverrides", out Dictionary<string, string>? processOverrides, ref error)
            || !Overrides(p, "projectOverrides", out Dictionary<string, string>? projectOverrides, ref error)
            || !Overrides(p, "switchDefaults", out Dictionary<string, string>? switchDefaults, ref error)
            || !SwitchDefaultsValid(switchDefaults, ref error))
        {
            return null;
        }

        string? userDir = null;
        if (Present(p, "userPresetDirectory") is { } u)
        {
            if (u.ValueKind != JsonValueKind.String)
            {
                error = "userPresetDirectory must be an absolute directory path";
                return null;
            }

            userDir = u.GetString();
        }

        return new PresetSelectionRequest(vendor, printer, process, filaments, maps, volumes, follows, nozzleFilament,
            printerOverrides, processOverrides, projectOverrides, origins, userDir) { SwitchDefaults = switchDefaults };
    }

    /// <summary><c>switchDefaults</c>（我方扩展，可缺省）：U1-TCO 开关的本机默认，键须是 13 个开关之一、值须读得出（<see
    /// cref="SlicerNet.Core.Config.U1tcoSwitches.Canonical"/>）。</summary>
    internal static bool SwitchDefaultsValid(IReadOnlyDictionary<string, string>? values, ref string? error)
    {
        if (values is null)
        {
            return true;
        }

        foreach (KeyValuePair<string, string> kv in values)
        {
            if (SlicerNet.Core.Config.U1tcoSwitches.IsRetired(kv.Key))
            {
                continue;   // 退役开关（负责人 12-18）：旧本机默认里可能还有，接受并忽略（PresetSelection 只看清单里的开关）
            }

            if (!SlicerNet.Core.Config.U1tcoSwitches.IsSwitch(kv.Key) || SlicerNet.Core.Config.U1tcoSwitches.Canonical(kv.Key, kv.Value) is null)
            {
                error = "Invalid switch default: " + kv.Key;
                return false;
            }
        }

        return true;
    }

    private static JsonElement? Present(JsonElement p, string name) =>
        p.TryGetProperty(name, out JsonElement e) && e.ValueKind != JsonValueKind.Null ? e : null;

    private static string? RequiredString(JsonElement p, string name, ref string? error)
    {
        if (Present(p, name) is { ValueKind: JsonValueKind.String } e)
        {
            return e.GetString();
        }

        error ??= "key '" + name + "' not found or not a string";
        return null;
    }

    private static bool Ints(JsonElement p, string name, out List<int>? values, ref string? error)
    {
        values = null;
        if (Present(p, name) is not { } e)
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.Array)
        {
            values = [];
            foreach (JsonElement x in e.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out int i))
                {
                    break;
                }

                values.Add(i);
            }

            if (values.Count == e.GetArrayLength())
            {
                return true;
            }
        }

        error = name + " must be an array of integers";
        values = null;
        return false;
    }

    private static bool Bool(JsonElement p, string name, out bool value, ref string? error)
    {
        value = false;
        if (Present(p, name) is not { } e)
        {
            return true;
        }

        if (e.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = e.GetBoolean();
            return true;
        }

        error = name + " must be a boolean";
        return false;
    }

    /// <summary>覆盖值：须为对象，每项值须为字符串（原版 apply_override）。</summary>
    private static bool Overrides(JsonElement p, string name, out Dictionary<string, string>? values, ref string? error)
    {
        values = null;
        if (Present(p, name) is not { } e)
        {
            return true;
        }

        if (e.ValueKind != JsonValueKind.Object)
        {
            error = "Preset overrides must be a JSON object";
            return false;
        }

        values = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (JsonProperty prop in e.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                error = "Invalid option for preset category: " + prop.Name;
                values = null;
                return false;
            }

            values[prop.Name] = prop.Value.GetString()!;
        }

        return true;
    }
}
