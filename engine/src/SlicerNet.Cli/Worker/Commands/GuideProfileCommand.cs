using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>guide-profile</c>：网页向导的机型、耗材元数据，形状照 RC2 候选导出〔RC2 guide_profile_candidate.inc〕：<c>model</c>（机型列表条目）、<c>machine</c>（系统打印机名 → {model, nozzle}）、
/// <c>filament</c>（耗材名 → {name, sub_path, vendor, type, models "[机型++喷嘴]…", selected 0}）、<c>process</c>（可见系统工艺 {name, sub_path}）。
/// 耗材照原版向导只收可实例化的〔照 Lix WebGuideDialog.cpp〕（RC2 候选未滤）。已安装状态不在此给出（应用另读偏好）。请求检查次序同原版（Busy 在 payload 之前）。
/// </summary>
internal sealed class GuideProfileCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } = new("guide-profile", CommandHandling.Self, "guide metadata of a bundled vendor (printer models, system printers, filaments, processes)");

    /// <summary>原生导出的字节上限（ORCA_GUIDE_PROFILE_MAX_JSON_BYTES）。</summary>
    private const int MaxJsonBytes = 4 * 1024 * 1024;

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new GuideProfileCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (DocumentSessionHost.Enabled && DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        JsonElement payload = request.Payload;
        bool ok = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("vendor", out JsonElement vendor) && vendor.ValueKind == JsonValueKind.String;
        if (ok)
        {
            int count = 0;
            foreach (JsonProperty _ in payload.EnumerateObject())
            {
                count++;
            }

            ok = count == 1;
        }

        if (!ok)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Guide query requires only a vendor identifier."));
            return true;
        }

        if (VendorProblem(payload.GetProperty("vendor")) is { } bad)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", bad));
            return true;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            context.Reply(WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return true;
        }

        string vendorName = payload.GetProperty("vendor").GetString()!;
        PresetCommandSupport.RunAndReply(request, context, () =>
        {
            VendorPresets vendor;
            try
            {
                vendor = library.Vendor(vendorName);
            }
            catch (PresetLibraryException e)
            {
                // 非法厂商标识是参数错误；随包预设缺失、损坏或继承解析失败是资源故障（同 presets 命令；原生导出对加载异常回配置错误）。
                return WorkerFrames.Response(request.RequestId, "result", e.Code == PresetLibraryException.InvalidVendor ? "InvalidArgument" : "ConfigurationInvalid", e.Message);
            }

            byte[] json = Build(vendor, library.ProfilesRoot);
            return json.Length >= MaxJsonBytes
                ? WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", "Guide profile JSON exceeds supported size")
                : WorkerFrames.Response(request.RequestId, "result", "Success", data: w => w.WriteRawValue(json, skipInputValidation: true));
        });
        return true;
    }

    /// <summary>向导元数据（见类说明）。</summary>
    internal static byte[] Build(VendorPresets vendor, string profilesRoot)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", 1);
            w.WriteString("inventoryScope", "loaded-system-vendor-bundle");
            w.WriteBoolean("resolvedSliceConfiguration", false);
            w.WriteBoolean("installedStateProvided", false);

            // 机型：厂商索引 machine_model_list 的次序。默认耗材照原版 unescape、排序去重、去掉开头的空项。
            w.WriteStartArray("model");
            foreach (VendorModel m in vendor.Models)
            {
                string cover = Path.Combine(profilesRoot, vendor.Vendor, m.ListName + "_cover.png");
                if (!File.Exists(cover))
                {
                    cover = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(profilesRoot)) ?? profilesRoot, "web", "image", "printer", m.ListName + "_cover.png");
                }

                w.WriteStartObject();
                w.WriteString("model", m.ListName);
                w.WriteString("name", m.Name);
                w.WriteString("vendor", vendor.Vendor);
                w.WriteString("nozzle_diameter", string.Join(';', m.NozzleDiameters));
                w.WriteString("materials", string.Join(';', m.GuideMaterials));
                w.WriteString("cover", FileUri(cover));
                w.WriteString("nozzle_selected", string.Empty);
                w.WriteString("sub_path", string.Empty);
                w.WriteEndObject();
            }

            w.WriteEndArray();

            // 系统打印机 → 机型、喷嘴（printer_model 为空的不列）。
            var machines = new Dictionary<string, (string Model, string Nozzle)>(StringComparer.Ordinal);
            w.WriteStartObject("machine");
            foreach (ResolvedPreset p in vendor.Printers)
            {
                if (VendorPresets.Text(p, "printer_model") is not { Length: > 0 } model || VendorPresets.Text(p, "printer_variant") is not { } nozzle || machines.ContainsKey(p.Name))
                {
                    continue;
                }

                machines[p.Name] = (model, nozzle);
                w.WriteStartObject(p.Name);
                w.WriteString("model", model);
                w.WriteString("nozzle", nozzle);
                w.WriteEndObject();
            }

            w.WriteEndObject();

            w.WriteStartObject("filament");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ResolvedPreset f in vendor.Filaments)
            {
                if (!f.Instantiable || !seen.Add(f.Name))
                {
                    continue;
                }

                var models = new StringBuilder();
                foreach (string printer in Elements(f, "compatible_printers"))
                {
                    if (machines.TryGetValue(printer, out (string Model, string Nozzle) m))
                    {
                        models.Append('[').Append(m.Model).Append("++").Append(m.Nozzle).Append(']');
                    }
                }

                w.WriteStartObject(f.Name);
                w.WriteString("name", f.Name);
                w.WriteString("sub_path", string.Empty);
                w.WriteString("vendor", First(Elements(f, "filament_vendor")));
                w.WriteString("type", First(Elements(f, "filament_type")));
                w.WriteString("models", models.ToString());
                w.WriteNumber("selected", 0);
                w.WriteEndObject();
            }

            w.WriteEndObject();

            w.WriteStartArray("process");
            foreach (ResolvedPreset p in vendor.Processes)
            {
                if (p.Instantiable)
                {
                    w.WriteStartObject();
                    w.WriteString("name", p.Name);
                    w.WriteString("sub_path", string.Empty);
                    w.WriteEndObject();
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static string First(IReadOnlyList<string> values) => values.Count > 0 ? values[0] : string.Empty;

    private static IReadOnlyList<string> Elements(ResolvedPreset p, string key) =>
        p.Document.TryGet(key, out ConfigValue? v) && v is not null ? (v.Shape == ValueShape.Vector ? v.Elements : [v.Text]) : [];

    /// <summary>绝对路径转 file URI，非保留字节按 %XX 编码。</summary>
    internal static string FileUri(string path)
    {
        string value = Path.GetFullPath(path).Replace('\\', '/');
        var encoded = new StringBuilder(value.Length);
        foreach (byte c in Encoding.UTF8.GetBytes(value))
        {
            if (c is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~' or (byte)'/' or (byte)':')
            {
                encoded.Append((char)c);
            }
            else
            {
                encoded.Append('%').Append("0123456789ABCDEF"[c >> 4]).Append("0123456789ABCDEF"[c & 15]);
            }
        }

        string e = encoded.ToString();
        return e.StartsWith("//", StringComparison.Ordinal) ? "file:" + e : e.StartsWith('/') ? "file://" + e : "file:///" + e;
    }

    /// <summary>原版 Worker 在调原生之前对 vendor 的两条检查。</summary>
    private static string? VendorProblem(JsonElement vendor)
    {
        string text;
        try
        {
            text = vendor.GetString()!;
        }
        catch (System.InvalidOperationException)
        {
            // 孤立代理项的转义读不成字符串。
            return "Vendor is not valid UTF-8 text.";
        }

        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 || text.Contains('\0', System.StringComparison.Ordinal))
        {
            return "Vendor must be a bounded UTF-8 identifier.";
        }

        try
        {
            _ = new System.Text.UTF8Encoding(false, true).GetByteCount(text);
        }
        catch (System.Text.EncoderFallbackException)
        {
            return "Vendor is not valid UTF-8 text.";
        }

        return null;
    }
}
