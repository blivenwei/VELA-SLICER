using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>user-presets</c>：列出用户目录里的用户预设。只读，不改会话。应用读 <c>processes</c>；耗材、打印机两类另放 <c>filaments</c>、<c>printers</c>（应用忽略未知字段）。
/// </summary>
internal sealed class UserPresetsCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } = new("user-presets", CommandHandling.Partial, "user presets of <directory>/{process,filament,machine}; forwarded when a preset's variant columns differ from its parent's");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new UserPresetsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        string? bad = UserPresetRequests.Check(request, ["vendor", "directory"]);
        string vendor = string.Empty;
        string directory = string.Empty;
        bad ??= UserPresetRequests.Vendor(request, out vendor);
        bad ??= UserPresetRequests.Directory(request, out directory);
        if (bad is not null)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", bad));
            return true;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return true;
        }

        PresetCommandSupport.RunAndReply(request, context, () =>
        {
            VendorPresets presets;
            try
            {
                presets = library.Vendor(vendor);
            }
            catch (PresetLibraryException e)
            {
                // 用户预设命令里厂商包的错误是 InvalidArgument（形状表 3 节），与 presets 不同。
                return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", e.Message);
            }

            UserPresetSet set;
            try
            {
                set = UserPresets.Load(presets, directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", "User preset directory cannot be read: " + e.Message);
            }

            // 有列布局与父预设不同的用户预设时整条请求转原版（按列对位未做，按位置报的值会错）。
            foreach (IReadOnlyList<UserPreset> list in new[] { set.Processes, set.Filaments, set.Printers })
            {
                foreach (UserPreset p in list)
                {
                    if (p.NeedsColumnMapping)
                    {
                        return null;
                    }
                }
            }

            return WorkerFrames.Response(request.RequestId, "result", "Success", data: w => Write(w, presets, set));
        });
        return true;
    }

    private static void Write(Utf8JsonWriter w, VendorPresets presets, UserPresetSet set)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion", 1);
        List("processes", set.Processes);
        List("filaments", set.Filaments);
        List("printers", set.Printers);
        w.WritePropertyName("rejected");
        w.WriteStartArray();
        foreach (UserPresetRejection r in set.Rejected)
        {
            w.WriteStartObject();
            w.WriteString("file", r.File);
            w.WriteString("message", r.Message);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();

        void List(string name, IReadOnlyList<UserPreset> items)
        {
            w.WritePropertyName(name);
            w.WriteStartArray();
            foreach (UserPreset p in items)
            {
                w.WriteStartObject();
                w.WriteString("name", p.Preset.Name);
                w.WriteString("inherits", p.Inherits);
                w.WriteString("file", p.File);
                w.WritePropertyName("compatiblePrinters");
                w.WriteStartArray();
                foreach (string s in VendorPresets.Strings(p.Preset, PresetCompatibility.CompatiblePrinters))
                {
                    w.WriteStringValue(s);
                }

                w.WriteEndArray();
                w.WritePropertyName("values");
                w.WriteStartObject();
                foreach (KeyValuePair<string, string> kv in p.Values)
                {
                    w.WriteString(kv.Key, kv.Value);
                }

                w.WriteEndObject();
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }
    }
}

/// <summary>Request checks shared by <c>user-presets</c> and <c>user-preset-command</c> (the original's texts).</summary>
internal static class UserPresetRequests
{
    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    public static string? Check(WorkerRequest request, string[] allowed)
    {
        if (request.Payload.ValueKind != JsonValueKind.Object)
        {
            return "User preset request must be a JSON object";
        }

        foreach (JsonProperty p in request.Payload.EnumerateObject())
        {
            if (Array.IndexOf(allowed, p.Name) < 0)
            {
                return "Unknown user preset request field: " + p.Name;
            }
        }

        return null;
    }

    public static string? Vendor(WorkerRequest request, out string vendor) => Required(request, "vendor", out vendor);

    public static string? Required(WorkerRequest request, string field, out string value)
    {
        value = request.PayloadString(field) ?? string.Empty;
        return value.Length == 0 ? field + " is required" : null;
    }

    public static string? Directory(WorkerRequest request, out string directory)
    {
        directory = request.PayloadString("directory") ?? string.Empty;
        if (directory.Length == 0 || !Path.IsPathFullyQualified(directory))
        {
            return "directory must be an absolute directory path";
        }

        try
        {
            directory = Path.GetFullPath(directory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "directory must be an absolute directory path";
        }

        return null;
    }

    public static string? Type(WorkerRequest request, out PresetCategory category)
    {
        category = PresetCategory.Process;
        switch (request.PayloadString("type"))
        {
            case null or "":
                return "type is required";
            case "process":
                return null;
            case "filament":
                category = PresetCategory.Filament;
                return null;
            case "printer":
                category = PresetCategory.Machine;
                return null;
            default:
                return "Unsupported user preset type";
        }
    }

    /// <summary>The original's preset-name rules; error text or null.</summary>
    public static string? Name(string name)
    {
        if (Encoding.UTF8.GetByteCount(name) is 0 or > 120)
        {
            return "Preset name exceeds 120 bytes";
        }

        foreach (char c in name)
        {
            if (c < 0x20 || c == 0x7F || "<>:\"/\\|?*".Contains(c, StringComparison.Ordinal))
            {
                return "Preset name contains a character not allowed in file names: " + name;
            }
        }

        if (name[0] == ' ' || name[^1] is ' ' or '.')
        {
            return "Preset name cannot start or end with a space or end with a period";
        }

        int dot = name.IndexOf('.', StringComparison.Ordinal);
        string stem = dot < 0 ? name : name[..dot];
        foreach (string r in Reserved)
        {
            if (string.Equals(stem, r, StringComparison.OrdinalIgnoreCase))
            {
                return "Preset name is a reserved device name";
            }
        }

        return null;
    }

    public static string? SystemClash(VendorPresets presets, PresetCategory category, string name)
    {
        foreach (ResolvedPreset p in presets.Tree.Presets)
        {
            if (p.Category == category && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return p.Name;
            }
        }

        return null;
    }
}
