using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>presets</c>：一个厂商的系统预设目录。只读，不改会话、不释放作业。各项的 <c>compatiblePrinters</c> 照原版为预设自己的显式 <c>compatible_printers</c> 列表，没有时为空表（不做"解析后列表"）。
/// </summary>
internal sealed class PresetsCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } = new("presets", CommandHandling.Self, "system preset catalog of <resources>/profiles/<vendor>.json");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new PresetsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (PresetCommandSupport.RequiredString(request, "vendor", out string? error) is not { } vendor)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", error));
            return true;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return true;
        }

        // 可选 userPresetDirectory：目录叠进用户打印机与耗材预设（创建打印机的独立预设与克隆耗材），兼容与缺省槽照常求。
        string? userDirectory = null;
        if (request.Payload.TryGetProperty("userPresetDirectory", out JsonElement u) && u.ValueKind != JsonValueKind.Null)
        {
            // 同 user-presets 的 directory 检查（绝对路径、能规整）。
            string? text = u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            try
            {
                userDirectory = text is { Length: > 0 } && System.IO.Path.IsPathFullyQualified(text) ? System.IO.Path.GetFullPath(text) : null;
            }
            catch (System.Exception e) when (e is System.ArgumentException or System.NotSupportedException or System.IO.PathTooLongException)
            {
                userDirectory = null;
            }

            if (userDirectory is null)
            {
                context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "userPresetDirectory must be an absolute directory path"));
                return true;
            }
        }

        PresetCommandSupport.RunAndReply(request, context, () =>
        {
            VendorPresets presets;
            try
            {
                presets = library.Vendor(vendor);
                if (userDirectory is not null)
                {
                    presets = presets.WithUserPresets(userDirectory);
                }
            }
            catch (PresetLibraryException)
            {
                // 原版取目录走 KernelSession.ReadString，失败时丢掉原生消息，回 null。
                return WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", null);
            }

            return WorkerFrames.Response(request.RequestId, "result", "Success", data: w => WriteCatalog(w, presets, vendor));
        });
        return true;
    }

    /// <summary>The catalog object. String fields are the original's serialized text, never numbers.</summary>
    internal static void WriteCatalog(Utf8JsonWriter w, VendorPresets presets, string vendor)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion", 1);
        w.WriteString("vendor", vendor);
        w.WritePropertyName("printers");
        w.WriteStartArray();
        foreach (ResolvedPreset p in presets.Printers)
        {
            w.WriteStartObject();
            Common(w, presets, p);
            Field(w, "printerModel", p, "printer_model");
            Field(w, "printerVariant", p, "printer_variant");
            int nozzles = System.Math.Max(1, VendorPresets.Count(p, "nozzle_diameter"));
            w.WriteNumber("nozzleCount", nozzles);
            bool semm = VendorPresets.Text(p, "single_extruder_multi_material") == "1";
            w.WriteNumber("maxFilaments", semm ? System.Math.Max(nozzles, 64) : nozzles);
            Names(w, "defaultFilaments", presets.DefaultFilaments(p));
            Names(w, "compatibleFilaments", presets.CompatibleFilaments(p));
            w.WriteString("defaultProcess", VendorPresets.RawString(p, "default_print_profile"));
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WritePropertyName("processes");
        w.WriteStartArray();
        foreach (ResolvedPreset p in presets.Processes)
        {
            w.WriteStartObject();
            Common(w, presets, p);
            Field(w, "layerHeight", p, "layer_height");
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WritePropertyName("filaments");
        w.WriteStartArray();
        foreach (ResolvedPreset p in presets.Filaments)
        {
            w.WriteStartObject();
            Common(w, presets, p);
            Field(w, "filamentType", p, "filament_type");
            // 侧栏耗材下拉按厂商分子菜单（取 filament_vendor[0]，同上游 PresetComboBoxes.cpp）。
            Field(w, "filamentVendor", p, "filament_vendor");
            // 设备页材料设置显示系统预设的 K：原样给行文本，多列（按喷嘴变体）逗号分隔。
            Field(w, "pressureAdvance", p, "pressure_advance");
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void Common(Utf8JsonWriter w, VendorPresets presets, ResolvedPreset p)
    {
        w.WriteString("name", p.Name);
        Names(w, "compatiblePrinters", p.Document.Get(PresetCompatibility.CompatiblePrinters) is { Shape: ValueShape.Vector } list ? list.Elements : []);
    }

    private static void Field(Utf8JsonWriter w, string name, ResolvedPreset p, string key)
    {
        if (VendorPresets.Text(p, key) is { } text)
        {
            w.WriteString(name, text);
        }
    }

    private static void Names(Utf8JsonWriter w, string name, IReadOnlyList<string> values)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (string v in values)
        {
            w.WriteStringValue(v);
        }

        w.WriteEndArray();
    }
}
