using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.ThreeMf.Write;

namespace SlicerNet.Core.Session;

/// <summary>全量保存三条命令共用的 14 项绑定。记录的值相等即原版的绑定相等（字符串逐字比较）。</summary>
public sealed record FullSaveBinding(Guid SessionId, Guid WorkerGeneration, Guid RequestId, Guid AuthorityId, ulong NativeRevision, long SceneRevision,
    Guid ContentKey, long LocationGeneration, string SourceSha256, string BridgeSha256, string ResourcesSha256, int SaveSchemaVersion, int ComparisonSchemaVersion,
    int UnknownEntryPolicyVersion);

/// <summary>一个源条目的决定（应答 <c>entries[]</c>）。</summary>
public sealed record FullSaveEntry(string InputPath, string InputSha256, string OutputPath, string OutputSha256, string Disposition, string Proof);

/// <summary>全量保存一步的结果：<see cref="ErrorCode"/> 为 Success 或原版的码，<see cref="Message"/> 为原版文字（可为 null）。</summary>
public sealed record FullSaveOutcome(string ErrorCode, string? Message)
{
    public bool Succeeded => ErrorCode == SessionOutcome.Success;

    internal static readonly FullSaveOutcome Success = new(SessionOutcome.Success, null);
}

/// <summary>一个已受理的全量保存草稿：受理时的绑定、源权威、暂存路径与摘要、受理时的会话与事实（比较的参照）、源条目决定、文件租约。只比一次。</summary>
public sealed class FullSaveDraft : IDisposable
{
    internal FullSaveDraft(Guid id, FullSaveBinding binding, ProjectAuthority source, FullSaveFileLease files, DocumentState state, ProjectFacts facts,
        string stageSha256, string sourceBefore, string sourceAfter, IReadOnlyList<FullSaveEntry> entries)
    {
        Id = id;
        Binding = binding;
        Source = source;
        Files = files;
        State = state;
        Facts = facts;
        StageSha256 = stageSha256;
        SourceBeforeSha256 = sourceBefore;
        SourceAfterSha256 = sourceAfter;
        Entries = entries;
    }

    public Guid Id { get; }

    public FullSaveBinding Binding { get; }

    public ProjectAuthority Source { get; }

    internal FullSaveFileLease Files { get; }

    internal DocumentState State { get; }

    internal ProjectFacts Facts { get; }

    public string StagePath => Files.StagePath;

    public string StageSha256 { get; }

    public string SourceBeforeSha256 { get; }

    public string SourceAfterSha256 { get; }

    public IReadOnlyList<FullSaveEntry> Entries { get; }

    /// <summary>已比过（进入比较即置位，失败也不能再比）。</summary>
    public bool Compared { get; internal set; }

    public void Dispose() => Files.Dispose();
}

/// <summary>compare 成功的证明。</summary>
public sealed record FullSaveProof(Guid ReopenedProofId, ulong ReopenedNativeRevision, IReadOnlyList<string> VerifiedDomains);

/// <summary>
/// 工程全量保存（<c>project-full-save-prepare</c> / <c>-compare</c> / <c>-release</c>）：照 RC2 project_full_save.inc。写出与重开比较复用
/// project-save（<see cref="ProjectSave.BuildWritePlan"/>、<see cref="ProjectSave.VerifyProject"/>）。进程级草稿登记表：活草稿上限 8，已释放草稿的回放窗 64 条
/// 。
/// </summary>
public static class ProjectFullSave
{
    public const int MaximumDrafts = 8;

    public const int ReplayWindow = 64;

    /// <summary>源副本与暂存的字节上限 8 GiB。</summary>
    public const long MaximumFileBytes = 8L << 30;

    /// <summary>compare 回执的 13 个域。</summary>
    public static readonly ImmutableArray<string> Domains =
    [
        "ModelInstances", "AllPlatesConfiguration", "EmbeddedPresets", "PerHeadMappings", "Paint", "Cut", "Cad", "TextSvg", "Thumbnails", "Auxiliary",
        "ProjectMetadata", "UnknownRelationships", "PublishedConfiguration",
    ];

    /// <summary>compare 失败时托管侧的固定文字。</summary>
    public const string CompareFailed = "Native full-save reopen/comparison failed.";

    public const uint PhaseCopy = 1, PhaseWriter = 2, PhaseArchive = 3, PhaseReopen = 4, PhaseCompare = 5, PhasePrepared = 6;

    /// <summary>盘配置可写的键。</summary>
    private static readonly HashSet<string> PlateKeys = new(StringComparer.Ordinal)
    {
        "curr_bed_type", "print_sequence", "first_layer_print_sequence", "other_layers_print_sequence", "other_layers_print_sequence_nums", "spiral_mode",
        "filament_map_mode", "filament_map", "filament_volume_map",
    };

    /// <summary>写出器已知生成的条目。</summary>
    private static readonly HashSet<string> KnownGenerated = new(StringComparer.Ordinal)
    {
        "[Content_Types].xml", "_rels/.rels", "3D/3dmodel.model", "3D/_rels/3dmodel.model.rels", "Metadata/project_settings.config", "Metadata/model_settings.config",
        "Metadata/slice_info.config", "Metadata/filament_sequence.json", "Metadata/layer_heights_profile.txt", "Metadata/layer_config_ranges.xml",
        "Metadata/brim_ear_points.txt", "Metadata/custom_gcode_per_layer.xml", "Metadata/orca_cad.bin", "Metadata/SnapOrca_cad.bin",
    };

    private static readonly Regex PresetEntry = new("^Metadata/(process|filament|machine)_settings_[0-9]+\\.config$", RegexOptions.CultureInvariant);
    private static readonly Regex ObjectEntry = new("^3D/Objects/[^/]+\\.model$", RegexOptions.CultureInvariant);
    private static readonly Regex PngEntry = new("^Metadata/(plate_[0-9]+(_small)?|plate_no_light_[0-9]+|top_[0-9]+|pick_[0-9]+)\\.png$", RegexOptions.CultureInvariant);

    private static readonly object Gate = new();
    private static readonly SortedDictionary<Guid, FullSaveDraft> Drafts = [];
    private static readonly SortedDictionary<Guid, (FullSaveBinding Binding, FullSaveOutcome Result)> Released = [];
    private static readonly Queue<Guid> ReleasedOrder = new();

    /// <summary>权威仍是当前的：登记的同一权威、会话 ID、<c>nativeRevision</c>、<c>publishedSceneRevision</c>、<c>sourceSha256</c>（逐字）都相同；否则 null。</summary>
    public static ProjectAuthority? Current(FullSaveBinding b)
    {
        ArgumentNullException.ThrowIfNull(b);
        ProjectAuthority? a = ProjectAuthorities.Bind(b.SessionId, b.AuthorityId, b.NativeRevision);
        return a is not null && a.PublishedSceneRevision == b.SceneRevision && string.Equals(a.Identity.SourceSha256, b.SourceSha256, StringComparison.Ordinal)
            ? a
            : null;
    }

    /// <summary>prepare 受理前的草稿检查：草稿数、请求 ID 未用过。通过返回 null。</summary>
    public static FullSaveOutcome? AdmitPrepare(FullSaveBinding b)
    {
        ArgumentNullException.ThrowIfNull(b);
        lock (Gate)
        {
            if (Drafts.Count >= MaximumDrafts)
            {
                return new("Unsupported", "Full-save resource quota is exhausted.");
            }

            if (Drafts.Values.Any(x => x.Binding.RequestId == b.RequestId) || Released.Values.Any(x => x.Binding.RequestId == b.RequestId))
            {
                return new("InvalidArgument", "Save acceptance request was already issued.");
            }

            return null;
        }
    }

    /// <summary>compare 的草稿绑定：草稿存在、受理绑定相同、源为同一权威；否则 null。</summary>
    public static FullSaveDraft? FindDraft(Guid draftId, FullSaveBinding b, ProjectAuthority source)
    {
        lock (Gate)
        {
            return Drafts.TryGetValue(draftId, out FullSaveDraft? d) && d.Binding == b && ReferenceEquals(d.Source, source) ? d : null;
        }
    }

    /// <summary>
    /// 写出（受理之后，后台）：文件租约 → 原生判定（编辑层、范围、暂存、盘图）→ 写到暂存 → 源不变量 → 条目决定 → 暂存摘要。成功返回未登记的草稿（调用方 <see cref="TryPublish"/>），失败返回码与文字（草稿为 null，租约
    /// 已放）。
    /// </summary>
    public static FullSaveOutcome Prepare(ProjectAuthority source, FullSaveBinding b, string stage, PresetLibrary library, GeneratorIdentity generator,
        Action<uint, int, long, long> progress, CancellationToken cancel, out FullSaveDraft? draft)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(progress);
        draft = null;
        FullSaveOutcome opened = FullSaveFileLease.Open(source.InputPath, stage, b, cancel, out FullSaveFileLease? files);
        if (!opened.Succeeded)
        {
            return opened;
        }

        bool keep = false;
        try
        {
            FullSaveOutcome written = Write(source, b, files!, library, generator, progress, cancel, out draft);
            keep = written.Succeeded;
            return written;
        }
        catch (FullSaveLeaseException e)
        {
            return new("InvalidArgument", e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new("IoError", e.Message);
        }
        finally
        {
            if (!keep)
            {
                files!.Dispose();
                draft = null;
            }
        }
    }

    private static FullSaveOutcome Write(ProjectAuthority source, FullSaveBinding b, FullSaveFileLease files, PresetLibrary library, GeneratorIdentity generator,
        Action<uint, int, long, long> progress, CancellationToken cancel, out FullSaveDraft? draft)
    {
        draft = null;
        string stage = files.StagePath;

        if (File.Exists(stage) || Directory.Exists(stage) || !Directory.Exists(Path.GetDirectoryName(stage)))
        {
            return new("InvalidArgument", "Staging must not already exist and its parent must exist.");
        }

        files.ValidateMarker();
        DocumentState state = source.Session.Current;
        ProjectFacts facts = source.Facts;
        if (state.Revision != b.NativeRevision)
        {
            return new("InvalidArgument", "Save requires current accepted authority, fresh ordinary-file staging and strict options");
        }

        // 配置编辑过的工程不在全量保存范围内。
        if (!facts.GlobalOverrides.IsEmpty)
        {
            return new("Unsupported", "Edited project parameters are not part of complete save yet");
        }

        SortedDictionary<string, Inventory> input;
        List<string> directories;
        try
        {
            input = ReadInventory(facts.ArchivePath, out directories);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new("IoError", e.Message);
        }

        if (Scope(state, facts, input, directories) is { } scope)
        {
            return new("Unsupported", scope);
        }

        // 逐层自定义 G-code 与盘集改动、工程配置、盘图、部件策略：同 project-save；全量保存不写颜色来源条目。
        if (ProjectSave.BuildWritePlan(source, null, library, generator, out ProjectSaveOutcome? refusal, colourTransfer: false, keepPlateImages: true) is not { } plan)
        {
            return new(refusal!.ErrorCode, refusal.Message);
        }

        progress(PhaseCopy, -1, 0, 1);
        cancel.ThrowIfCancellationRequested();

        // 暂存的祖先不能是符号链接。
        for (string? parent = Path.GetDirectoryName(stage); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (new DirectoryInfo(parent).LinkTarget is not null)
            {
                return new("InvalidArgument", "Staging symlink alias rejected");
            }
        }

        if (Resources(state, facts, input) is { } resources)
        {
            return new("Unsupported", resources);
        }

        string before = SourceInvariant(source);
        progress(PhaseWriter, -1, 0, 1);
        cancel.ThrowIfCancellationRequested();
        try
        {
            ThreeMfPackageWriter.WriteFreshFile(plan.State, generator, stage, plan.Table);
        }
        catch (ThreeMfWriteException e)
        {
            // 原生：暂存已被别人建出为 "Fresh managed staging creation failed"，写出器失败为 "Real native full-project writer returned false"（异常走 IoError）。
            return new("IoError", e.InnerException is IOException && File.Exists(stage) ? "Fresh managed staging creation failed" : "Real native full-project writer returned false");
        }

        string after = SourceInvariant(source);
        if (before != after)
        {
            return new("Unsupported", "Native writer unexpectedly changed source authority");
        }

        progress(PhaseArchive, -1, 0, 1);
        SortedDictionary<string, Inventory> output;
        try
        {
            output = ReadInventory(stage, out _);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new("IoError", e.Message);
        }

        if (Decisions(input, output, out List<FullSaveEntry> entries) is { } decision)
        {
            return new("Unsupported", decision);
        }

        string sha;
        try
        {
            sha = FileSha256(stage, cancel);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new("IoError", e.Message);
        }

        progress(PhasePrepared, -1, 1, 1);
        draft = new FullSaveDraft(Guid.NewGuid(), b, source, files, plan.State, plan.Facts, sha, before, after, entries);
        return FullSaveOutcome.Success;
    }

    /// <summary>登记写好的草稿：锁内再查权威当前（否则 <c>Cancelled</c>）与草稿数。失败时调用方释放草稿。</summary>
    public static FullSaveOutcome TryPublish(FullSaveDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (Gate)
        {
            if (!ReferenceEquals(Current(draft.Binding), draft.Source))
            {
                return new("Cancelled", "Source changed before save acceptance.");
            }

            if (Drafts.Count >= MaximumDrafts)
            {
                return new("Unsupported", "Full-save resource quota is exhausted.");
            }

            if (!Drafts.TryAdd(draft.Id, draft))
            {
                throw new InvalidOperationException("Save resource token collision.");
            }

            return FullSaveOutcome.Success;
        }
    }

    /// <summary>compare（受理之后，后台）：只比一次 → 租约 → 暂存无重解析点、≤ 8 GiB、摘要相符 →记"已比" → 重开比较（project-save 的重开比较）与照拷条目的字节核对 → 暂存在重开期间未变。</summary>
    public static FullSaveOutcome Compare(FullSaveDraft draft, string stageSha256, PresetLibrary library, Action<uint, int, long, long> progress,
        CancellationToken cancel, out FullSaveProof? proof)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(progress);
        proof = null;
        try
        {
            return CompareCore(draft, stageSha256, library, progress, cancel, out proof);
        }
        catch (FullSaveLeaseException e)
        {
            return new("InvalidArgument", e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new("IoError", e.Message);
        }
    }

    private static FullSaveOutcome CompareCore(FullSaveDraft draft, string stageSha256, PresetLibrary library, Action<uint, int, long, long> progress,
        CancellationToken cancel, out FullSaveProof? proof)
    {
        proof = null;
        if (draft.Compared)
        {
            return new("Unsupported", "Draft comparison was already attempted.");
        }

        draft.Files.ValidateMarker();
        FullSaveFileLease.RejectReparse(draft.StagePath);
        string sha;
        using (var guard = new FileStream(draft.StagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
        {
            if (guard.Length > MaximumFileBytes)
            {
                return new("Unsupported", "Saved output exceeds byte budget.");
            }

            sha = Convert.ToHexStringLower(SHA256.HashData(guard));
        }

        if (sha != stageSha256 || sha != draft.StageSha256)
        {
            return new("ProtocolMismatch", "Output bytes differ from accepted writer receipt.");
        }

        draft.Compared = true;
        progress(PhaseReopen, -1, 0, 1);
        cancel.ThrowIfCancellationRequested();
        string? difference = ProjectSave.VerifyProject(draft.StagePath, draft.State, draft.Facts, library, cancel);
        if (difference is not null && MemoryCheck.IsMemoryText(difference))
        {
            // 读回时内存不够：回看得懂的 "Not enough memory" 句（负责人 2026-12-18），不换成固定的比较失败文字。
            return new("Unsupported", difference);
        }

        if (difference is not null)
        {
            // 原生：读不回为 IoError / InvalidArgument，语义不同为 Unsupported；托管侧文字固定。
            return new(difference.StartsWith("Saved project does not reopen:", StringComparison.Ordinal) ? "IoError" : "Unsupported", CompareFailed);
        }

        progress(PhaseCompare, -1, 0, 1);
        cancel.ThrowIfCancellationRequested();
        try
        {
            SortedDictionary<string, Inventory> input = ReadInventory(draft.Facts.ArchivePath, out _);
            SortedDictionary<string, Inventory> output = ReadInventory(draft.StagePath, out _);
            if (!CarriedBytesMatch(draft, input, output) || !CustomGcodeProjectionMatches(draft.StagePath, draft.State) || FileSha256(draft.StagePath, cancel) != sha)
            {
                return new("Unsupported", CompareFailed);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new("IoError", CompareFailed);
        }

        progress(PhaseCompare, -1, 1, 1);
        proof = new FullSaveProof(Guid.NewGuid(), 1, Domains);
        return FullSaveOutcome.Success;
    }

    /// <summary>compare 发布前：权威仍当前、草稿仍是同一个登记项。</summary>
    public static bool StillPublished(FullSaveDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (Gate)
        {
            return ReferenceEquals(Current(draft.Binding), draft.Source) && Drafts.TryGetValue(draft.Id, out FullSaveDraft? d) && ReferenceEquals(d, draft);
        }
    }

    /// <summary>release：活草稿绑定须与受理相同；释放（租约），结果进 64 条回放窗；已释放的同一绑定重放当时结果；都不是回 InvalidArgument。不动暂存文件。</summary>
    public static FullSaveOutcome Release(Guid draftId, FullSaveBinding b)
    {
        ArgumentNullException.ThrowIfNull(b);
        lock (Gate)
        {
            if (Drafts.TryGetValue(draftId, out FullSaveDraft? d))
            {
                if (d.Binding != b)
                {
                    return new("InvalidArgument", "Draft release binding differs from its acceptance.");
                }

                Drafts.Remove(draftId);
                FullSaveOutcome result = FullSaveOutcome.Success;
                try
                {
                    d.Dispose();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    result = new("IoError", e.Message);
                }

                while (ReleasedOrder.Count >= ReplayWindow)
                {
                    Released.Remove(ReleasedOrder.Dequeue());
                }

                Released.Add(draftId, (b, result));
                ReleasedOrder.Enqueue(draftId);
                return result;
            }

            if (Released.TryGetValue(draftId, out (FullSaveBinding Binding, FullSaveOutcome Result) replay) && replay.Binding == b)
            {
                return replay.Result;
            }

            return new("InvalidArgument", "Draft resource is unknown or outside its bounded replay window.");
        }
    }

    // ---- 范围、盘图、条目决定 ----

    internal readonly record struct Inventory(string Sha256, long Length);

    /// <summary>读包的条目清单（文件条目；<paramref name="directories"/> 为目录条目名）。重名抛 <see cref="InvalidDataException"/>。</summary>
    private static SortedDictionary<string, Inventory> ReadInventory(string path, out List<string> directories)
    {
        var result = new SortedDictionary<string, Inventory>(StringComparer.Ordinal);
        directories = [];
        using ZipArchive zip = ZipFile.OpenRead(path);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                directories.Add(entry.FullName);
                continue;
            }

            using Stream s = entry.Open();
            string sha = Convert.ToHexStringLower(SHA256.HashData(s));
            if (!result.TryAdd(entry.FullName, new Inventory(sha, entry.Length)))
            {
                throw new InvalidDataException("Duplicate archive inventory");
            }
        }

        return result;
    }

    private static bool IsPng(string name) =>
        PngEntry.IsMatch(name) || name is "Auxiliaries/.thumbnails/thumbnail_3mf.png" or "Auxiliaries/.thumbnails/thumbnail_middle.png" or "Auxiliaries/.thumbnails/thumbnail_small.png";

    private static bool IsDocument(string name) =>
        name.StartsWith("Auxiliaries/Documents/", StringComparison.Ordinal) && name.Length > 4 && name.EndsWith(".txt", StringComparison.Ordinal);

    // 贴花条目由 DecalParts 按会话重写。
    private static bool IsGenerated(string name) => KnownGenerated.Contains(name) || PresetEntry.IsMatch(name) || ObjectEntry.IsMatch(name) || DecalPersistence.IsDecalEntry(name);

    /// <summary>本库能判定的几条保存范围检查，次序同原版。通过返回 null，否则返回原版文字（<c>Unsupported</c>）。</summary>
    private static string? Scope(DocumentState state, ProjectFacts facts, SortedDictionary<string, Inventory> input, List<string> directories)
    {
        if (!facts.MembershipVerified || !facts.ConfigurationSupported || state.Plates.IsEmpty)
        {
            return "Full-save needs canonical membership/reconstructed presets";
        }

        if (input.ContainsKey("Metadata/orca_cad.bin") || input.ContainsKey("Metadata/SnapOrca_cad.bin"))
        {
            return "CAD reference graph proof is not implemented";
        }

        foreach (DocumentPlate plate in state.Plates)
        {
            foreach (string key in plate.Config.Keys)
            {
                if (!PlateKeys.Contains(key))
                {
                    return "Plate config key not represented by fixed writer";
                }
            }
        }

        var instances = new HashSet<(ulong, ulong)>();
        foreach (DocumentObject o in state.Objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                instances.Add((o.Id, i.Id));
            }
        }

        var members = new HashSet<(ulong, ulong)>();
        foreach (DocumentPlate plate in state.Plates)
        {
            foreach ((ulong, ulong) m in plate.Members ?? [])
            {
                if (!instances.Contains(m) || !members.Add(m))
                {
                    return "Canonical membership invalid";
                }
            }
        }

        if (members.Count != instances.Count)
        {
            return "Unassigned instance would be lost";
        }

        foreach (string name in input.Keys)
        {
            if (!IsGenerated(name) && !IsPng(name) && !IsDocument(name))
            {
                return "Unknown input entry lacks proved writer policy";
            }
        }

        return directories.Count > 0 ? "Explicit ZIP directories require unimplemented entry decisions" : null;
    }

    /// <summary>
    /// 工作流动过的盘（摘要缩略图路径已清空）的盘图与 <c>Auxiliaries/.thumbnails/*</c> 为陈旧，本库不收外部渲染，即回 "Edited resource requires fresh renderer receipt"；每块盘
    /// 须带盘图与小图；文档须为 ≤ 1 MiB 的纯 UTF-8。
    /// </summary>
    private static string? Resources(DocumentState state, ProjectFacts facts, SortedDictionary<string, Inventory> input)
    {
        var dirty = new List<int>();
        foreach (DocumentPlate plate in state.Plates)
        {
            if (facts.Plates.TryGetValue(plate.EntityId, out ProjectPlatePlan? plan) && plan.ThumbnailPath.Length == 0)
            {
                dirty.Add(plan.SourceIndex + 1);
            }
        }

        foreach (string name in input.Keys)
        {
            if (!IsPng(name) && !IsDocument(name))
            {
                continue;
            }

            foreach (int n in dirty)
            {
                string k = n.ToString(CultureInfo.InvariantCulture);
                if (name == "Metadata/plate_" + k + ".png" || name == "Metadata/plate_" + k + "_small.png" || name == "Metadata/plate_no_light_" + k + ".png"
                    || name == "Metadata/top_" + k + ".png" || name == "Metadata/pick_" + k + ".png" || name.StartsWith("Auxiliaries/.thumbnails/", StringComparison.Ordinal))
                {
                    return "Edited resource requires fresh renderer receipt";
                }
            }

            if (IsDocument(name) && input[name].Length > 1024 * 1024)
            {
                return "Auxiliary document size exceeded";
            }
        }

        foreach (DocumentPlate plate in state.Plates)
        {
            string picture = facts.Plates.TryGetValue(plate.EntityId, out ProjectPlatePlan? plan) ? plan.ThumbnailPath : string.Empty;
            if (!picture.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !input.ContainsKey(picture) || !input.ContainsKey(picture[..^4] + "_small.png"))
            {
                return "Every plate needs current ordinary and small PNG";
            }
        }

        return null;
    }

    /// <summary>源包每个条目一条决定；输出里没有对应条目或文档字节变了返回原版文字。</summary>
    private static string? Decisions(SortedDictionary<string, Inventory> input, SortedDictionary<string, Inventory> output, out List<FullSaveEntry> entries)
    {
        entries = [];
        foreach (KeyValuePair<string, Inventory> i in input)
        {
            string target = i.Key;
            string disposition = "Generated", proof = "KnownGeneratedStructure";
            if (target == "Metadata/SnapOrca_cad.bin")
            {
                target = "Metadata/orca_cad.bin";
            }

            if (target.StartsWith("3D/Objects/", StringComparison.Ordinal))
            {
                target = "3D/3dmodel.model";
                disposition = "Rewritten";
                proof = "VerifiedReferenceRewrite";
            }

            if (target.EndsWith(".rels", StringComparison.Ordinal))
            {
                disposition = "Rewritten";
                proof = "VerifiedReferenceRewrite";
            }

            if (IsPng(i.Key) || IsDocument(i.Key))
            {
                disposition = "Preserved";
                proof = "OpaqueNoReferences";
            }

            if (!output.TryGetValue(target, out Inventory o))
            {
                // 逐层自定义 G-code 由会话重写，没有盘带条目时不写（空文档、只有超出盘数的条目）；省略在比较时按投影核对（CustomGcodeProjectionMatches），这里不出决定。贴花条目同样由会话重写：贴花删光后不再写出，脱钩条目改写到
                // detached-<n>。
                if (string.Equals(i.Key, "Metadata/custom_gcode_per_layer.xml", StringComparison.OrdinalIgnoreCase) || DecalPersistence.IsDecalEntry(i.Key))
                {
                    continue;
                }

                return "Input entry has no proved output decision";
            }

            if (disposition == "Preserved" && o.Sha256 != i.Value.Sha256)
            {
                if (!IsPng(i.Key))
                {
                    return "Opaque document changed";
                }

                disposition = "Rewritten";
                proof = "VerifiedReferenceRewrite";
            }

            entries.Add(new FullSaveEntry(i.Key, i.Value.Sha256, target, o.Sha256, disposition, proof));
        }

        return null;
    }

    /// <summary>
    /// 照拷条目的字节核对：各盘写出的盘图 / 小图与盘记录所指的源条目相同；文档、内嵌预设与源包同名条目相同。逐层自定义 G-code 由会话写出，另按投影核对（<see cref="CustomGcodeProjectionMatches"/>）。
    /// </summary>
    private static bool CarriedBytesMatch(FullSaveDraft draft, SortedDictionary<string, Inventory> input, SortedDictionary<string, Inventory> output)
    {
        for (int p = 0; p < draft.State.Plates.Length; p++)
        {
            if (!draft.Facts.Plates.TryGetValue(draft.State.Plates[p].EntityId, out ProjectPlatePlan? plan) || plan.ThumbnailPath.Length == 0)
            {
                continue;
            }

            string n = (p + 1).ToString(CultureInfo.InvariantCulture);
            if (!Same(input, plan.ThumbnailPath, output, "Metadata/plate_" + n + ".png")
                || !Same(input, plan.ThumbnailPath[..^4] + "_small.png", output, "Metadata/plate_" + n + "_small.png"))
            {
                return false;
            }
        }

        foreach (string name in input.Keys)
        {
            if ((IsDocument(name) || PresetEntry.IsMatch(name)) && !Same(input, name, output, name))
            {
                return false;
            }
        }

        return true;

        static bool Same(SortedDictionary<string, Inventory> a, string from, SortedDictionary<string, Inventory> b, string to) =>
            a.TryGetValue(from, out Inventory x) && b.TryGetValue(to, out Inventory y) && x.Sha256 == y.Sha256;
    }

    /// <summary>
    /// 逐层自定义 G-code 的投影核对（重开后各盘条目与模型逐条相等）：暂存包的<c>Metadata/custom_gcode_per_layer.xml</c> 与按会话盘记录、所写工程配置重算的全文相同（会话没有条目时暂存包也没有这个条目）。
    /// </summary>
    private static bool CustomGcodeProjectionMatches(string stagePath, DocumentState state)
    {
        using ZipArchive zip = ZipFile.OpenRead(stagePath);
        byte[]? settings = null, written = null;
        foreach (ZipArchiveEntry e in zip.Entries)
        {
            if (e.FullName == "Metadata/project_settings.config")
            {
                settings = ReadAll(e);
            }
            else if (string.Equals(e.FullName, "Metadata/custom_gcode_per_layer.xml", StringComparison.OrdinalIgnoreCase))
            {
                written = ReadAll(e);
            }
        }

        if (state.Plates.IsEmpty)
        {
            return true; // 没有盘记录时写出器照源包原文拷贝（CustomGcodeParts）
        }

        string? expected = CustomGcodeParts.Build(state, CustomGcodeParts.SettingsText(settings));
        return expected is null ? written is null : written is not null && Encoding.UTF8.GetString(written) == expected;

        static byte[] ReadAll(ZipArchiveEntry e)
        {
            using Stream s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }

    /// <summary>
    /// 源不变量（原生 <c>save_source_invariant_v2</c>：序列化的工程状态）：本库为权威当前会话与工程事实的规范描述的 SHA-256（修订号、对象 / 部件 / 网格 / 实例、盘与成员、文件配置与编辑层）。只用于证明写出没有改
    /// 动源。
    /// </summary>
    internal static string SourceInvariant(ProjectAuthority authority)
    {
        DocumentState s = authority.Session.Current;
        ProjectFacts f = authority.Facts;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sb = new StringBuilder();
        sb.Append("slicecore-source-invariant-v1\n").Append(s.Revision.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (DocumentObject o in s.Objects)
        {
            sb.Append("o ").Append(o.Id.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(o.Name).Append('\n');
            Settings(sb, o.Config);
            foreach (double v in o.LayerHeightProfile)
            {
                sb.Append(BitConverter.DoubleToInt64Bits(v).ToString(CultureInfo.InvariantCulture)).Append(' ');
            }

            foreach (DocumentVolume v in o.Volumes)
            {
                sb.Append("v ").Append(v.Id.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(v.Name).Append(' ').Append(v.Type.ToString()).Append(' ');
                Matrix(sb, v.Transform);
                Settings(sb, v.Config);
                hash.AppendData(Encoding.UTF8.GetBytes(sb.ToString()));
                sb.Clear();
                hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(v.Mesh.CoordinatesMm.AsSpan()));
                hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(v.Mesh.Triangles.AsSpan()));
                foreach (string? c in v.PaintColor)
                {
                    sb.Append(c ?? "\0").Append('|');
                }
            }

            foreach (DocumentInstance i in o.Instances)
            {
                sb.Append("i ").Append(i.Id.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(i.Printable ? '1' : '0').Append(i.AutoDrop ? '1' : '0').Append(' ');
                Matrix(sb, i.Transform);
            }
        }

        foreach (DocumentPlate p in s.Plates)
        {
            sb.Append("p ").Append(p.EntityId.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(p.Name).Append(' ').Append(p.Locked ? '1' : '0').Append('\n');
            Settings(sb, p.Config);
            foreach ((ulong o, ulong i) in p.Members ?? [])
            {
                sb.Append(o.ToString(CultureInfo.InvariantCulture)).Append(':').Append(i.ToString(CultureInfo.InvariantCulture)).Append(' ');
            }
        }

        sb.Append("g\n");
        Settings(sb, f.GlobalConfig);
        sb.Append("e\n");
        Settings(sb, f.GlobalOverrides);
        hash.AppendData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        static void Settings(StringBuilder sb, ImmutableSortedDictionary<string, string> map)
        {
            foreach (KeyValuePair<string, string> kv in map)
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            }
        }

        static void Matrix(StringBuilder sb, Mesh.Affine34 m)
        {
            foreach (double v in (ReadOnlySpan<double>)[m.A00, m.A01, m.A02, m.A03, m.A10, m.A11, m.A12, m.A13, m.A20, m.A21, m.A22, m.A23])
            {
                sb.Append(BitConverter.DoubleToInt64Bits(v).ToString(CultureInfo.InvariantCulture)).Append(' ');
            }

            sb.Append('\n');
        }
    }

    internal static string FileSha256(string path, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }
}

/// <summary>
/// 全量保存的文件租约：只读守住自有副本、打开应用的 <c>暂存.reserve</c> 并核对其内容，一直持有到 release。原版非 Windows 直接回 Unsupported；本库照做其余检查，拒写租约的探测只在 Windows 上做。
/// </summary>
public sealed class FullSaveFileLease : IDisposable
{
    private readonly FileStream source;
    private readonly FileStream marker;
    private readonly Guid request;

    private FullSaveFileLease(FileStream source, FileStream marker, string stage, Guid request)
    {
        this.source = source;
        this.marker = marker;
        StagePath = stage;
        this.request = request;
    }

    public string StagePath { get; }

    /// <summary>次序与文字照原版；校验文字（原版 JsonException）回 InvalidArgument，读写失败回 IoError 与 .NET 文本。</summary>
    internal static FullSaveOutcome Open(string sourcePath, string stagePath, FullSaveBinding binding, CancellationToken cancel, out FullSaveFileLease? lease)
    {
        lease = null;
        FileStream? src = null;
        FileStream? mark = null;
        try
        {
            cancel.ThrowIfCancellationRequested();
            string sourceFull = Path.GetFullPath(sourcePath);
            string stage = Path.GetFullPath(stagePath);
            if (stage.Equals(sourceFull, StringComparison.OrdinalIgnoreCase) || File.Exists(stage) || Directory.Exists(stage))
            {
                return new("InvalidArgument", "Stage already exists or replaces the source.");
            }

            RejectReparse(sourceFull);
            RejectReparse(Path.GetDirectoryName(stage)!);
            RejectReparse(stage + ".reserve");
            src = new FileStream(sourceFull, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            if (src.Length > ProjectFullSave.MaximumFileBytes)
            {
                return new("Unsupported", "Source exceeds file byte budget.");
            }

            string sha = Convert.ToHexStringLower(SHA256.HashData(src));
            if (sha != binding.SourceSha256)
            {
                return new("ProtocolMismatch", "Guarded source differs from accepted authority digest.");
            }

            mark = new FileStream(stage + ".reserve", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
            var opened = new FullSaveFileLease(src, mark, stage, binding.RequestId);
            opened.ValidateMarker();
            src = null;
            mark = null;
            lease = opened;
            return FullSaveOutcome.Success;
        }
        catch (FullSaveLeaseException e)
        {
            return new("InvalidArgument", e.Message);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new("InvalidArgument", e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new("IoError", e.Message);
        }
        finally
        {
            mark?.Dispose();
            src?.Dispose();
        }
    }

    /// <summary>恰 32 字节、内容为受理请求 ID 的 "N" 形式；Windows 上应用仍持拒写租约。不合抛 <see cref="FullSaveLeaseException"/>。</summary>
    internal void ValidateMarker()
    {
        if (marker.Length != 32)
        {
            throw new FullSaveLeaseException("Exact 32-byte accepted reservation required.");
        }

        marker.Position = 0;
        Span<byte> bytes = stackalloc byte[32];
        marker.ReadExactly(bytes);
        if (!bytes.SequenceEqual(Encoding.ASCII.GetBytes(request.ToString("N"))))
        {
            throw new FullSaveLeaseException("Reservation request does not match original save acceptance.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var probe = new FileStream(StagePath + ".reserve", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
        {
            return;
        }

        throw new FullSaveLeaseException("Application is no longer holding its deny-write reservation lease.");
    }

    /// <summary>路径及每一级祖先都不能是重解析点（符号链接等）。祖先不存在时抛 .NET 的 IO 异常。</summary>
    internal static void RejectReparse(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new FullSaveLeaseException("Save path cannot traverse a reparse point.");
            }
        }
    }

    public void Dispose()
    {
        try
        {
            marker.Dispose();
        }
        finally
        {
            source.Dispose();
        }
    }
}

public sealed class FullSaveLeaseException : Exception
{
    public FullSaveLeaseException()
    {
    }

    public FullSaveLeaseException(string message)
        : base(message)
    {
    }

    public FullSaveLeaseException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
