using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using SlicerNet.Cli.Worker.Export24;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>model-project-save</c>：把模型模式会话存成原版工程 3MF〔RC2 orca_save_model_project_json〕。会话即权威：载荷中的输入路径、配置、预设、对象设置、涂色只作形式检查，写出的是会话状态。
/// 工程配置与改动的存法见 <see cref="ProjectSave"/>；盘图取应用给的 PNG，小图按原版派生（<see cref="ProjectFileParts"/>）。先写临时文件，以本引擎导入器重读并与会话比较，相同才换上目标。
/// 颜色来源写进 <c>Metadata/u1_colour_transfer.json</c>（<see cref="ColourSourceParts"/>）；2.4 兼容导出（compatibility）尚未实现，回 Unsupported。
/// </summary>
internal sealed class ModelProjectSaveCommand : IWorkerCommand
{
    private const int MaximumPlates = 36; // Lix PartPlate.hpp MAX_PLATE_COUNT（应用 PlateOpProtocol.MaximumPlates）

    private static readonly string[] Required = ["inputPath", "configurationJson", "presets", "outputPath", "overwrite"];
    private static readonly string[] Optional = ["objectConfigs", "paintPath", "allPlates", "compatibility", "colourSource", "plateThumbnails"];

    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("model-project-save", CommandHandling.Self, "document session: saves the session as a project 3MF");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ModelProjectSaveCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (Decode(request.Payload, out Input? input) is { } invalid)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", invalid);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        if (SlicerNet.Core.Session.ProjectAuthorities.IsProtectedInput(input!.OutputPath) || SamePath(input.OutputPath, input.InputPath) || (session.Current.Source is { } src && SamePath(input.OutputPath, src.Path)))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", "The project cannot replace an owned or current source input.");
            return true;
        }

        if (!session.TryBeginOperation())
        {
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        bool scheduled = false;
        try
        {
            if (session.Current.Mode == DocumentMode.Project)
            {
                DocumentSessionHost.Reply(request, context, "Unsupported", "model-project-save is a model-mode command.");
                return true;
            }

            // 同原版：保存换掉原生上下文的输入，留存作业先释放。
            if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
            {
                DocumentSessionHost.Reply(request, context, "Busy", failed);
                return true;
            }

            PresetCommandSupport.RunAndReply(request, context, () =>
            {
                try
                {
                    return Run(request, context, input);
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

    private static string Run(WorkerRequest request, WorkerCommandContext context, Input input)
    {
        // 目标检查与前提，次序与文字同原版〔RC2 project_save_target、orca_save_model_project_json〕。
        string target = input.OutputPath;

        // 2.4 兼容导出：原版先把工程存到目标同目录的临时 .3mf，原生层的目标检查对的是这个临时路径。
        string checkedPath = input.Compatibility is null ? target : Path.Combine(Path.GetDirectoryName(target) ?? string.Empty, ".export.3mf");
        string ext = Path.GetExtension(checkedPath);
        if (!Path.IsPathFullyQualified(checkedPath) || !string.Equals(ext, ".3mf", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(checkedPath).Length <= 4)
        {
            return DocumentSessionHost.Result(request, "InvalidArgument", "Save path must be an absolute .3mf file path");
        }

        if (!Directory.Exists(Path.GetDirectoryName(checkedPath)))
        {
            return DocumentSessionHost.Result(request, "IoError", "Save folder does not exist");
        }

        // 目标已存在（文件、目录或链接）不先拒：照原版到最后改名（File.Move）时才失败，见写出处。

        DocumentState state = DocumentSessionHost.Session.Current;
        if (state.Objects.IsEmpty)
        {
            return DocumentSessionHost.Result(request, "ImportFailed", "Import a model before saving a project");
        }

        if (state.Presets?.Sources is not { } sources)
        {
            return DocumentSessionHost.Result(request, "Unsupported", "Select printer, process and filament presets before saving a project");
        }

        // 原版保存前整模型替换涂色；保存成功后涂色留在会话（原版的上下文即换成所存模型）。
        DocumentState original = state;
        if (input.PaintPath is { } paintPath)
        {
            try
            {
                using JsonDocument paint = PaintEdit.Read(Path.GetFullPath(paintPath));
                state = PaintEdit.Import(state, paint.RootElement, MixedFilamentEdit.MaterialCount(state.Config));
            }
            catch (PaintException e)
            {
                return DocumentSessionHost.Result(request, e.Code, e.Message);
            }
            catch (MixedFilamentException e)
            {
                return DocumentSessionHost.Result(request, "InternalError", e.Message);
            }

            state = DecalDerivation.Refresh(state); // 换了涂色的状态写出前刷新贴花派生
        }

        // 兼容导出拒绝派生失败的贴花对象；保存照常（贴花参数照存，保留的派生零件照写）。
        if (input.Compatibility is not null && DecalDerivation.SliceError(state) is { } decalFailed)
        {
            return DocumentSessionHost.Result(request, "ConfigurationInvalid", decalFailed);
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            return DocumentSessionHost.Result(request, "ConfigurationInvalid", PresetCommandSupport.NoResources);
        }

        VendorPresets vendor;
        try
        {
            vendor = library.Vendor(sources.Request.Vendor);
        }
        catch (PresetLibraryException e)
        {
            return DocumentSessionHost.Result(request, "ConfigurationInvalid", e.Message);
        }

        // 盘图：盘号须在场景的盘数之内。
        int plates = Math.Max(1, state.Plates.Length);
        var thumbnails = new Dictionary<int, (byte[] Png, byte[] Small)>();
        foreach ((int plate, string path) in input.Thumbnails)
        {
            if (plate >= plates)
            {
                return DocumentSessionHost.Result(request, "InvalidArgument", "plateThumbnails names a plate outside the scene.");
            }

            byte[] png;
            try
            {
                png = File.ReadAllBytes(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return DocumentSessionHost.Result(request, "IoError", "Plate thumbnail could not be read");
            }

            if (ProjectSave.Thumbnail(png, out byte[] small) is { } bad)
            {
                return DocumentSessionHost.Result(request, "InvalidArgument", bad);
            }

            thumbnails[plate] = (png, small);
        }

        GeneratorIdentity generator = DocumentSessionHost.Generator;
        PresetTree tree = vendor.Tree;
        if (ProjectSave.ProjectSettings(state, vendor, generator.OrcaFormatVersion, out string? code, out string? message) is not { } settings)
        {
            return DocumentSessionHost.Result(request, code!, message);
        }

        var files = new ProjectFileParts(settings, thumbnails);
        var colour = new ColourSourceParts(input.ColourSource);
        // filament_sequence.json：原版 model-project-save 同经 store_bbs_3mf 带新建的盘记录写出，每块盘空序列（FilamentSequenceParts）。
        PartPolicyTable table = new PartPolicyTable().Add(new FilamentSequenceParts(carrySource: false)).Add(files).Add(new ProjectArtefactParts()).Add(new GeometryParts()).Add(new ModelSettingsParts(files))
            .Add(new EmbossFileParts()).Add(new CustomGcodeParts(CustomGcodeParts.SettingsText(settings))).Add(colour).Add(new DecalParts()).Add(new AssemblyModelParts())
            .Add(new EmbeddedProcessParts(settings, sourcePresetsKept: false));
        (string Code, string? Message)? Save(string path, bool overwrite)
        {
            string? difference = null;
            bool verified = false;
            try
            {
                ThreeMfPackageWriter.Write(state, generator, path, table, temp =>
                {
                    difference = ProjectSave.Verify(temp, state, tree, CancellationToken.None);
                    verified = difference is null;
                    return verified;
                }, replaceExisting: overwrite);
                return null;
            }
            catch (ThreeMfWriteException e)
            {
                // 源包颜色来源不合同应用 Worker 回 Unsupported（ProjectColourTransfer.Save）。写出、核对都过了而最后改名失败（目标已存在且不覆盖等）：
                // 原版原生层存到暂存文件，再由 File.Move(stage, target, overwrite) 换上，回其 .NET 异常原文。
                return colour.Problem is not null ? ("Unsupported", colour.Problem)
                    : difference is not null ? ("InternalError", difference)
                    : verified && e.InnerException is IOException or UnauthorizedAccessException ? ("IoError", ProjectSave.MoveFailureMessage(e.InnerException!, path))
                    : ("IoError", "Native 3MF writer failed");
            }
        }

        if (input.Compatibility is { } compatibility)
        {
            // 原版：先按现行格式存到临时文件（不覆盖、不带 compatibility），再降级导出。
            bool saved = false;
            Snapmaker24ExportResult exported = Snapmaker24Wiring.Run(target, input.Overwrite, compatibility, library, ProjectConfigEditSupport.FlushDataDir(context),
                temp =>
                {
                    (string Code, string? Message)? failed = Save(temp, false);
                    saved = failed is null;
                    return failed;
                }, CancellationToken.None);
            if (saved && !ReferenceEquals(state, original))
            {
                DocumentSessionHost.Session.TryCommit(original.Revision, state, out _);
            }

            return DocumentSessionHost.Result(request, exported.ErrorCode, exported.Message, exported.Report is { } report ? report.Write : null);
        }

        if (Save(target, input.Overwrite) is { } failure)
        {
            return DocumentSessionHost.Result(request, failure.Code, failure.Message);
        }

        // 会话由本命令占用（BeginOperation），修订号不会变；换不进时涂色留待下次导入。
        if (!ReferenceEquals(state, original))
        {
            DocumentSessionHost.Session.TryCommit(original.Revision, state, out _);
        }

        return DocumentSessionHost.Result(request, SessionOutcome.Success, null);
    }

    // ---- 载荷（应用 ProjectSaveProtocol.DecodeModelSave） ----

    private sealed record Input(string InputPath, string OutputPath, bool Overwrite, Snapmaker24ExportOptions? Compatibility, ColourSource? ColourSource, List<(int Plate, string Path)> Thumbnails)
    {
        /// <summary>应用的涂色文件（orca-paint/1），保存前整模型替换会话涂色；没给为 null。</summary>
        public string? PaintPath { get; init; }
    }

    private static string? Decode(JsonElement p, out Input? input)
    {
        input = null;
        if (p.ValueKind != JsonValueKind.Object)
        {
            return "Payload must be a JSON object.";
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        bool exact = true;
        foreach (JsonProperty prop in p.EnumerateObject())
        {
            exact &= names.Add(prop.Name) && (Array.IndexOf(Required, prop.Name) >= 0 || Array.IndexOf(Optional, prop.Name) >= 0);
        }

        foreach (string r in Required)
        {
            exact &= names.Contains(r);
        }

        if (!exact)
        {
            return "Fields must be exactly " + string.Join(", ", Required) + " (optional " + string.Join(", ", Optional) + ").";
        }

        const string Incompatible = "Invalid or incompatible request.";
        Snapmaker24ExportOptions? compatibility = null;
        if (Present(p, "compatibility") is { } compatibilityValue)
        {
            if (!ValidCompatibility(compatibilityValue))
            {
                return "compatibility accepts acceptAdjustments (boolean) and filamentIdentity (0, 1 or 2).";
            }

            compatibility = Snapmaker24Wiring.Options(compatibilityValue);
        }

        if (p.GetProperty("inputPath") is not { ValueKind: JsonValueKind.String } inputPath || p.GetProperty("outputPath") is not { ValueKind: JsonValueKind.String } outputPath
            || p.GetProperty("configurationJson") is not { ValueKind: JsonValueKind.String } configuration || p.GetProperty("presets") is not { ValueKind: JsonValueKind.Object } presets
            || p.GetProperty("overwrite") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } overwrite
            || (Present(p, "allPlates") is { } all && all.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
        {
            return Incompatible;
        }

        JsonElement? cs = Present(p, "colourSource");
        if (cs is { ValueKind: not JsonValueKind.Object })
        {
            return Incompatible;
        }

        ColourSource? colourSource = null;
        if (cs is { } given && (colourSource = ColourSource.Read(given)) is null)
        {
            return "Invalid colour source references.";
        }

        string inPath = inputPath.GetString()!;
        if (!DocumentSessionHost.IsValidPath(inPath) || !Path.IsPathFullyQualified(inPath))
        {
            return "inputPath must be an absolute path.";
        }

        string outPath = outputPath.GetString()!;
        if (!DocumentSessionHost.IsValidPath(outPath) || !Path.IsPathFullyQualified(outPath) || !string.Equals(Path.GetExtension(outPath), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return "outputPath must be an absolute .3mf path.";
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(configuration.GetString()!);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "configurationJson must be a JSON object.";
            }
        }
        catch (JsonException e)
        {
            return e.Message;
        }

        if (Present(presets, "filaments") is not { ValueKind: JsonValueKind.Array } filaments || filaments.GetArrayLength() == 0 || Present(presets, "filamentSlotOrigins") is not null)
        {
            return "presets must be a stored selection (filaments, no slot origins).";
        }

        if (Present(p, "objectConfigs") is { } oc)
        {
            if (oc.ValueKind != JsonValueKind.Array)
            {
                return Incompatible;
            }

            foreach (JsonElement x in oc.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Object || !Int(x, "objectIndex", out int o) || !Int(x, "volumeIndex", out int v))
                {
                    return Incompatible;
                }

                if (o < 0 || v < -1)
                {
                    return "Invalid object config index.";
                }
            }
        }

        if (Present(p, "paintPath") is { } paint
            && (paint.ValueKind != JsonValueKind.String || !DocumentSessionHost.IsValidPath(paint.GetString()) || !Path.IsPathFullyQualified(paint.GetString()!)))
        {
            return "paintPath must be an absolute path.";
        }

        var thumbnails = new List<(int, string)>();
        if (Present(p, "plateThumbnails") is { } pt)
        {
            const string Pictures = "plateThumbnails must name distinct plates with absolute PNG paths.";
            if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() > MaximumPlates)
            {
                return Pictures;
            }

            var seen = new HashSet<int>();
            foreach (JsonElement x in pt.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Object || !Int(x, "plate", out int plate) || Present(x, "path") is not { ValueKind: JsonValueKind.String } path
                    || plate < 0 || plate >= MaximumPlates || !DocumentSessionHost.IsValidPath(path.GetString()) || !Path.IsPathFullyQualified(path.GetString()!)
                    || !seen.Add(plate))
                {
                    return Pictures;
                }

                thumbnails.Add((plate, path.GetString()!));
            }
        }

        input = new Input(inPath, outPath, overwrite.ValueKind == JsonValueKind.True, compatibility, colourSource, thumbnails)
        {
            PaintPath = Present(p, "paintPath") is { ValueKind: JsonValueKind.String } paintPath ? paintPath.GetString() : null,
        };
        return null;
    }

    private static bool ValidCompatibility(JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty x in o.EnumerateObject())
        {
            if (!seen.Add(x.Name))
            {
                return false;
            }

            bool ok = x.Name switch
            {
                "acceptAdjustments" => x.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "filamentIdentity" => x.Value.ValueKind == JsonValueKind.Number && x.Value.TryGetInt32(out int mode) && mode is >= 0 and <= 2,
                _ => false,
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static JsonElement? Present(JsonElement p, string name) =>
        p.TryGetProperty(name, out JsonElement e) && e.ValueKind != JsonValueKind.Null ? e : null;

    private static bool Int(JsonElement o, string name, out int value)
    {
        value = 0;
        return o.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out value);
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
