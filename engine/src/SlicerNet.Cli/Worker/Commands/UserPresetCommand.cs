using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>user-preset-command</c>：只改用户预设文件，不改会话。<c>rename</c>、<c>delete</c>、<c>save</c>（含 <c>headEdits</c>，见 <see cref="UserPresetSave"/>）由我方处理。
/// rename 优于原版：先写好新文件再删旧文件；与 save 一样查只差大小写的重名；新文件用 save 的排版。
/// <c>patch</c>：只改一份用户耗材预设里给出的 <c>filament_shrink</c> 与 <c>u1tco_dimcal*</c> 附加成员；耗材预设的各操作都在跨进程锁里做。
/// </summary>
internal sealed class UserPresetCommand : IWorkerCommand
{
    /// <summary>One user preset change at a time: lookup, name checks and file moves form one step (requests run on the thread pool).</summary>
    private static readonly object Gate = new();

    private static readonly JsonWriterOptions SaveFormat = new()
    {
        Indented = true,
        IndentCharacter = '\t',
        IndentSize = 1,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal const string ExtensionPrefix = "u1tco_dimcal";

    internal const int ExtensionLimit = 256 * 1024;

    internal const string LockFileName = ".u1tco_dimcal.lock";

    /// <summary>跨进程锁的等待上限；测试可改小。</summary>
    internal static TimeSpan LockWait { get; set; } = TimeSpan.FromSeconds(5);

    public WorkerCommandCapability Capability { get; } = new("user-preset-command", CommandHandling.Self, "save (with headEdits), rename, delete and patch by SliceCore");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new UserPresetCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (request.Payload.ValueKind != JsonValueKind.Object)
        {
            context.Reply(Fail(request, "InvalidArgument", "User preset command must be a JSON object"));
            return true;
        }

        switch (request.PayloadString("op"))
        {
            case null or "":
                context.Reply(Fail(request, "InvalidArgument", "op is required"));
                return true;
            case "save":
                Save(request, context);
                return true;
            case "delete":
                Delete(request, context);
                return true;
            case "rename":
                Rename(request, context);
                return true;
            case "patch":
                Patch(request, context);
                return true;
            case { } op:
                context.Reply(Fail(request, "InvalidArgument", "Unknown user preset command: " + op));
                return true;
        }
    }

    private static string Fail(WorkerRequest request, string code, string message) => WorkerFrames.Response(request.RequestId, "result", code, message);

    private static string Locked(Func<string> work)
    {
        lock (Gate)
        {
            return work();
        }
    }

    private static string Ok(WorkerRequest request) => WorkerFrames.Response(request.RequestId, "result", "Success");

    /// <summary>
    /// 耗材预设的操作在同目录锁文件 <see cref="LockFileName"/> 里做：<c>FileShare.None</c> 独占，取不到时每 100 ms 重试，
    /// <see cref="LockWait"/> 内取不到回 <c>Busy</c>。每个工程页签、每个应用实例各有自己的 Worker 进程，核对与替换要在同一把锁里。别的类型不加锁。
    /// </summary>
    private static string FilamentLocked(WorkerRequest request, PresetCategory category, string directory, Func<string> work)
    {
        if (category != PresetCategory.Filament)
        {
            return work();
        }

        string dir = Path.Combine(directory, UserPresets.Subdirectory(category));
        FileStream? held = null;
        // 先试一次，之后每 100 ms 一次，最后一次在满等待时间（5 s：51 次）。
        long attempts = Math.Max(1, (long)Math.Ceiling(LockWait.TotalMilliseconds / 100)) + 1;
        while (held is null)
        {
            try
            {
                Directory.CreateDirectory(dir);
                held = new FileStream(Path.Combine(dir, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (IsSharingViolation(e))
            {
                if (--attempts <= 0)
                {
                    return Fail(request, "Busy", "User filament presets are being changed by another process");
                }

                Thread.Sleep(100);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }
        }

        using (held)
        {
            return work();
        }
    }

    private static bool IsSharingViolation(IOException e) => (e.HResult & 0xFFFF) is 32 or 33;

    /// <summary>
    /// <c>patch</c>：改一份已有用户耗材预设里给出的键，别的成员的名与值不变。<c>set</c> 只收 <c>filament_shrink</c>；
    /// <c>extensions</c> 的成员名以 <see cref="ExtensionPrefix"/> 开头，值为字符串时写入、为 null 时删除。文件字节的 SHA-256 须等于 <c>expectSha256</c>，
    /// 否则 <c>Busy</c>、文件不动。应答 <c>data</c> 为新文件字节的 SHA-256。
    /// </summary>
    private static void Patch(WorkerRequest request, WorkerCommandContext context)
    {
        string? bad = UserPresetRequests.Check(request, ["op", "vendor", "directory", "type", "name", "expectSha256", "set", "extensions"]);
        PresetCategory category = PresetCategory.Process;
        string vendor = string.Empty;
        string name = string.Empty;
        string directory = string.Empty;
        string expect = string.Empty;
        bad ??= UserPresetRequests.Type(request, out category);
        if (bad is null && category != PresetCategory.Filament)
        {
            bad = "Only filament user presets can be patched";
        }

        bad ??= UserPresetRequests.Vendor(request, out vendor);
        bad ??= UserPresetRequests.Required(request, "name", out name);
        bad ??= UserPresetRequests.Name(name);
        bad ??= UserPresetRequests.Directory(request, out directory);
        bad ??= UserPresetRequests.Required(request, "expectSha256", out expect);
        if (bad is null && (expect.Length != 64 || !IsLowerHex(expect)))
        {
            bad = "expectSha256 must be a lowercase hexadecimal SHA-256";
        }

        bool hasSet = request.HasPayload("set", out JsonElement set) && set.ValueKind != JsonValueKind.Null;
        bool hasExtensions = request.HasPayload("extensions", out JsonElement extensions) && extensions.ValueKind != JsonValueKind.Null;
        if (bad is null && !hasSet && !hasExtensions)
        {
            bad = "patch needs set or extensions";
        }

        string? shrink = null;
        if (bad is null && hasSet)
        {
            if (set.ValueKind != JsonValueKind.Object)
            {
                bad = "set must be a JSON object";
            }
            else
            {
                foreach (JsonProperty p in set.EnumerateObject())
                {
                    if (p.Name != "filament_shrink")
                    {
                        bad = "set takes only filament_shrink";
                        break;
                    }

                    if (p.Value.ValueKind != JsonValueKind.String)
                    {
                        bad = "filament_shrink must be a native serialized string";
                        break;
                    }

                    if (!UserPresetSave.TryCanonicalizeOption(p.Name, p.Value.GetString()!, out string canonical, out int count, out string? error))
                    {
                        context.Reply(Fail(request, "ConfigurationInvalid", error!));
                        return;
                    }

                    if (count != 1)
                    {
                        bad = "filament_shrink must have exactly one value in a filament preset";
                        break;
                    }

                    shrink = canonical;
                }
            }
        }

        var members = new List<(string Name, string? Value)>();
        if (bad is null && hasExtensions)
        {
            bad = Extensions(extensions, allowNull: true, members);
        }

        if (bad is not null)
        {
            context.Reply(Fail(request, "InvalidArgument", bad));
            return;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            context.Reply(Fail(request, "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return;
        }

        PresetCommandSupport.RunAndReply(request, context, () => Locked(() => FilamentLocked(request, category, directory, () =>
        {
            VendorPresets presets;
            try
            {
                presets = library.Vendor(vendor);
            }
            catch (PresetLibraryException e)
            {
                return Fail(request, "InvalidArgument", e.Message);
            }

            string dir = Path.Combine(directory, UserPresets.Subdirectory(category));
            string? file;
            try
            {
                file = Locate(presets, directory, category, name, out bool ambiguous);
                if (ambiguous)
                {
                    return Fail(request, "InvalidArgument", "Several user preset files have this name: " + name);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }

            if (file is null)
            {
                return Fail(request, "InvalidArgument", "User preset does not exist: " + name);
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                if (ParseUserFile(bytes) is not { } json)
                {
                    return Fail(request, "InvalidArgument", "Not a user preset file (\"from\":\"User\"): " + file);
                }

                if (!string.Equals(Sha256(bytes), expect, StringComparison.Ordinal))
                {
                    return Fail(request, "Busy", "User preset changed on disk");
                }

                if (shrink is not null)
                {
                    json["filament_shrink"] = new JsonArray(JsonValue.Create(shrink));
                }

                foreach ((string member, string? value) in members)
                {
                    if (value is null)
                    {
                        json.Remove(member);
                    }
                    else
                    {
                        json[member] = value;
                    }
                }

                byte[] text = SaveText(json);
                string tmp = Path.Combine(dir, ".patch-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(tmp, text);
                    File.Move(tmp, file, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmp))
                    {
                        File.Delete(tmp);
                    }
                }

                string sha = Sha256(text);
                return WorkerFrames.Response(request.RequestId, "result", "Success", null, w => w.WriteStringValue(sha));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }
        })));
    }

    /// <summary>
    /// 核对 <c>extensions</c> 并收进 <paramref name="members"/>：对象；成员名以 <see cref="ExtensionPrefix"/> 开头；
    /// 值为字符串（UTF-8 不超过 <see cref="ExtensionLimit"/>），<paramref name="allowNull"/> 时也可为 null（删除）。不合时返回原因。
    /// </summary>
    private static string? Extensions(JsonElement extensions, bool allowNull, List<(string Name, string? Value)> members)
    {
        if (extensions.ValueKind != JsonValueKind.Object)
        {
            return "extensions must be a JSON object";
        }

        foreach (JsonProperty p in extensions.EnumerateObject())
        {
            if (!p.Name.StartsWith(ExtensionPrefix, StringComparison.Ordinal))
            {
                return "extensions member names must start with " + ExtensionPrefix + ": " + p.Name;
            }

            if (p.Value.ValueKind == JsonValueKind.String)
            {
                string value = p.Value.GetString()!;
                if (Encoding.UTF8.GetByteCount(value) > ExtensionLimit)
                {
                    return "extensions member exceeds " + ExtensionLimit + " bytes: " + p.Name;
                }

                members.Add((p.Name, value));
            }
            else if (allowNull && p.Value.ValueKind == JsonValueKind.Null)
            {
                members.Add((p.Name, null));
            }
            else
            {
                return "extensions member must be a string" + (allowNull ? " or null" : string.Empty) + ": " + p.Name;
            }
        }

        return null;
    }

    private static bool IsLowerHex(string text)
    {
        foreach (char c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Delete(WorkerRequest request, WorkerCommandContext context)
    {
        string? bad = UserPresetRequests.Check(request, ["op", "directory", "type", "name"]);
        PresetCategory category = PresetCategory.Process;
        string name = string.Empty;
        string directory = string.Empty;
        bad ??= UserPresetRequests.Type(request, out category);
        bad ??= UserPresetRequests.Required(request, "name", out name);
        bad ??= UserPresetRequests.Name(name);
        bad ??= UserPresetRequests.Directory(request, out directory);
        if (bad is not null)
        {
            context.Reply(Fail(request, "InvalidArgument", bad));
            return;
        }

        PresetCommandSupport.RunAndReply(request, context, () => Locked(() => FilamentLocked(request, category, directory, () =>
        {
            string dir = Path.Combine(directory, UserPresets.Subdirectory(category));
            // 照原版按 <name>.json 找；该文件不在时再按预设名（json name）找。
            string direct = Path.Combine(dir, name + ".json");
            bool ambiguous = false;
            string? file = File.Exists(direct) ? direct : Find(dir, category, name, out ambiguous);
            if (ambiguous)
            {
                return Fail(request, "InvalidArgument", "Several user preset files have this name: " + name);
            }

            if (file is null)
            {
                return Fail(request, "InvalidArgument", "User preset does not exist: " + name);
            }

            try
            {
                if (ReadUserFile(file) is null)
                {
                    return Fail(request, "InvalidArgument", "Not a user preset file (\"from\":\"User\"): " + file);
                }

                File.Delete(file);
                File.Delete(Path.ChangeExtension(file, ".info"));
                return Ok(request);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }
        })));
    }

    private static void Save(WorkerRequest request, WorkerCommandContext context)
    {
        string? bad = UserPresetRequests.Check(request, ["op", "vendor", "directory", "type", "name", "parent", "configuration", "overwrite", "sourceHeads", "headEdits", "detach", "extensions"]);
        PresetCategory category = PresetCategory.Process;
        string vendor = string.Empty;
        string name = string.Empty;
        string parentName = string.Empty;
        string directory = string.Empty;
        bad ??= UserPresetRequests.Type(request, out category);

        // detach：存独立预设（父系统预设的完整配置叠上 configuration，无 inherits），打印机 / 耗材 / 工艺都可；
        // 创建打印机用它存新打印机与克隆的耗材、工艺。不带 detach 时只存工艺的差异预设。
        bool detach = false;
        if (bad is null && request.HasPayload("detach", out JsonElement dt) && dt.ValueKind != JsonValueKind.Null)
        {
            if (dt.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                bad = "detach must be a boolean";
            }

            detach = dt.ValueKind == JsonValueKind.True;
        }

        if (bad is null && category != PresetCategory.Process && !detach)
        {
            bad = "Only process user presets are supported";
        }

        if (bad is null && detach && ((request.HasPayload("sourceHeads", out JsonElement sh) && sh.ValueKind != JsonValueKind.Null)
            || (request.HasPayload("headEdits", out JsonElement hd) && hd.ValueKind != JsonValueKind.Null)))
        {
            bad = "detach does not take sourceHeads or headEdits";
        }

        bad ??= UserPresetRequests.Vendor(request, out vendor);
        bad ??= UserPresetRequests.Required(request, "name", out name);
        bad ??= UserPresetRequests.Required(request, "parent", out parentName);
        bad ??= UserPresetRequests.Directory(request, out directory);
        bad ??= UserPresetRequests.Name(name);
        JsonElement configuration = default;
        if (bad is null && (!request.HasPayload("configuration", out configuration) || configuration.ValueKind != JsonValueKind.Object))
        {
            bad = "configuration must be a JSON object of native serialized strings";
        }

        // extensions：只在 detach 时收，成员值只收字符串；建好独立预设后追加，一次写完。
        var extensionMembers = new List<(string Name, string? Value)>();
        if (bad is null && request.HasPayload("extensions", out JsonElement ext) && ext.ValueKind != JsonValueKind.Null)
        {
            bad = !detach ? "extensions needs detach" : Extensions(ext, allowNull: false, extensionMembers);
        }

        bool overwrite = false;
        if (bad is null && request.HasPayload("overwrite", out JsonElement ow) && ow.ValueKind != JsonValueKind.Null)
        {
            if (ow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                bad = "overwrite must be a boolean";
            }

            overwrite = ow.ValueKind == JsonValueKind.True;
        }

        if (bad is not null)
        {
            context.Reply(Fail(request, "InvalidArgument", bad));
            return;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            context.Reply(Fail(request, "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return;
        }

        JsonElement config = configuration.Clone();
        PresetCommandSupport.RunAndReply(request, context, () => Locked(() => FilamentLocked(request, category, directory, () =>
        {
            VendorPresets presets;
            try
            {
                presets = library.Vendor(vendor);
            }
            catch (PresetLibraryException e)
            {
                return Fail(request, "InvalidArgument", e.Message);
            }

            string kind = category switch { PresetCategory.Machine => "printer", PresetCategory.Filament => "filament", _ => "process" };
            ResolvedPreset? parent = presets.Tree.Find(category, parentName) is { } sp && string.Equals(sp.Name, parentName, StringComparison.Ordinal) ? sp : null;
            if (parent is null && detach)
            {
                // 独立预设再存（改了值保存、另存为）：父可以是本目录同类的独立用户预设（无 inherits、无需列对位），按它的完整配置起步。
                foreach (UserPreset u in UserPresets.Load(presets, directory).Of(category))
                {
                    if (u.Inherits.Length == 0 && !u.NeedsColumnMapping && string.Equals(u.Preset.Name, parentName, StringComparison.Ordinal))
                    {
                        parent = u.Preset;
                    }
                }
            }

            if (parent is null)
            {
                return Fail(request, "ConfigurationInvalid", "Parent is not a system " + kind + " preset of " + vendor + (detach ? " or a standalone user preset" : string.Empty) + ": " + parentName);
            }

            if (UserPresetRequests.SystemClash(presets, category, name) is { } system)
            {
                return Fail(request, "InvalidArgument", "A system " + kind + " preset is named " + system);
            }

            string dir = Path.Combine(directory, UserPresets.Subdirectory(category));
            string file = Path.Combine(dir, name + ".json");
            if (File.Exists(file) && !overwrite)
            {
                return Fail(request, "InvalidArgument", "User preset already exists: " + name);
            }

            // 带尺寸校准数据的预设不经 save 覆盖：覆盖会按请求重建 filament_shrink，可能把收缩率与校准数据拆开。
            if (File.Exists(file))
            {
                switch (CarriesExtensions(file))
                {
                    case null:
                        return Fail(request, "IoError", "User preset cannot be read: " + file);
                    case true:
                        return Fail(request, "InvalidArgument", "This preset carries dimension calibration data; change it with patch");
                }
            }

            // 只差大小写的另一个文件：覆盖也拒绝（照原版 user_presets.inc）。
            if (Directory.Exists(dir))
            {
                foreach (string f in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
                {
                    string stem = Path.GetFileNameWithoutExtension(f);
                    if (!string.Equals(stem, name, StringComparison.Ordinal) && string.Equals(stem, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail(request, "InvalidArgument", "A user preset with the same name in another case exists: " + Path.GetFileName(f));
                    }
                }
            }

            // detach：别的文件里已有同名（不分大小写）的用户预设时拒绝，否则会多出一份同名预设、读回仍是旧文件（用户目录按文件名序取第一个同名的）。
            if (detach)
            {
                // 逐个文件读文件内 name（含读入时被拒、被去重的文件），不用读入后的列表。
                string target = Path.GetFullPath(file);
                foreach (string f in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly) : [])
                {
                    if (!string.Equals(Path.GetFullPath(f), target, StringComparison.OrdinalIgnoreCase)
                        && UserPresets.NameIfLoadable(category, f) is { } other && string.Equals(other, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail(request, "InvalidArgument", "A user preset named " + other + " is stored in another file: " + Path.GetFileName(f));
                    }
                }
            }

            string presetType = category switch { PresetCategory.Machine => PresetCombiner.Printer, PresetCategory.Filament => PresetCombiner.Filament, _ => PresetCombiner.Print };
            var printKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(presetType), StringComparer.Ordinal);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty p in config.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    values[p.Name] = p.Value.GetString()!;
                }
                else if (printKeys.Contains(p.Name))
                {
                    return Fail(request, "ConfigurationInvalid", "Option values must be native serialized strings");
                }
            }

            List<int>? sourceHeads = null;
            if (request.HasPayload("sourceHeads", out JsonElement heads) && heads.ValueKind != JsonValueKind.Null)
            {
                sourceHeads = [];
                if (heads.ValueKind != JsonValueKind.Array)
                {
                    return Fail(request, "InvalidArgument", "sourceHeads must be an array of 0-based tool heads");
                }

                foreach (JsonElement h in heads.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Number || !h.TryGetInt32(out int head) || head < 0)
                    {
                        return Fail(request, "InvalidArgument", "sourceHeads must be an array of 0-based tool heads");
                    }

                    sourceHeads.Add(head);
                }

                if (sourceHeads.Count == 0)
                {
                    return Fail(request, "InvalidArgument", "sourceHeads names no tool head");
                }
            }

            JsonElement? headEdits = request.HasPayload("headEdits", out JsonElement he) && he.ValueKind != JsonValueKind.Null ? he : null;
            JsonObject? json = detach
                ? UserPresetSave.BuildDetached(parent, presetType, UserPresets.SettingsIdKey(category), VendorVersion(library, vendor), name, values, out string? code, out string? message)
                : UserPresetSave.Build(parent, VendorVersion(library, vendor), name, values, sourceHeads, headEdits, out code, out message);
            if (json is null)
            {
                return Fail(request, code!, message!);
            }

            foreach ((string member, string? value) in extensionMembers)
            {
                json[member] = value;
            }

            try
            {
                Directory.CreateDirectory(dir);
                // 先写临时文件再换上：写失败时旧文件不动（照原版 Config.cpp save_to_json 先序列化）。
                string tmp = Path.Combine(dir, ".save-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(tmp, SaveText(json));
                File.Move(tmp, file, overwrite: true);
                File.WriteAllText(Path.ChangeExtension(file, ".info"), UserPresetSave.Info, new UTF8Encoding(false));
                return File.Exists(file) ? Ok(request) : Fail(request, "IoError", "User preset was not written: " + file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }
        })));
    }

    /// <summary>
    /// 文件是 JSON 对象且有以 <see cref="ExtensionPrefix"/> 开头的成员。内容不是 JSON 的文件按没有算（覆盖保存照旧）；文件读不了时为 null（不能确认，不覆盖）。
    /// </summary>
    private static bool? CarriesExtensions(string file)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(WithoutBom(bytes).Span) is not JsonObject o)
            {
                return false;
            }

            foreach (KeyValuePair<string, JsonNode?> kv in o)
            {
                if (kv.Key.StartsWith(ExtensionPrefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private static string VendorVersion(PresetLibrary library, string vendor)
    {
        try
        {
            using var doc = JsonDocument.Parse(WithoutBom(File.ReadAllBytes(Path.Combine(library.ProfilesRoot, vendor + ".json"))));
            return doc.RootElement.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static void Rename(WorkerRequest request, WorkerCommandContext context)
    {
        string? bad = UserPresetRequests.Check(request, ["op", "vendor", "directory", "type", "name", "newName"]);
        PresetCategory category = PresetCategory.Process;
        string vendor = string.Empty;
        string name = string.Empty;
        string newName = string.Empty;
        string directory = string.Empty;
        bad ??= UserPresetRequests.Type(request, out category);
        bad ??= UserPresetRequests.Vendor(request, out vendor);
        bad ??= UserPresetRequests.Required(request, "name", out name);
        bad ??= UserPresetRequests.Required(request, "newName", out newName);
        bad ??= UserPresetRequests.Name(name);
        bad ??= UserPresetRequests.Name(newName);
        bad ??= UserPresetRequests.Directory(request, out directory);
        if (bad is not null)
        {
            context.Reply(Fail(request, "InvalidArgument", bad));
            return;
        }

        if (PresetCommandSupport.Library(context) is not { } library)
        {
            context.Reply(Fail(request, "ConfigurationInvalid", PresetCommandSupport.NoResources));
            return;
        }

        PresetCommandSupport.RunAndReply(request, context, () => Locked(() => FilamentLocked(request, category, directory, () =>
        {
            string dir = Path.Combine(directory, UserPresets.Subdirectory(category));
            string newFile = Path.Combine(dir, newName + ".json");
            VendorPresets presets;
            try
            {
                presets = library.Vendor(vendor);
            }
            catch (PresetLibraryException e)
            {
                return Fail(request, "InvalidArgument", e.Message);
            }

            // 与 user-presets 同一套读入规则选文件：列出的那个预设才是被改的那个。
            // 照原版按 <name>.json 找；该文件不在时取 user-presets 列出的同名预设的文件，再不然按预设名找。
            string? oldFile = File.Exists(Path.Combine(dir, name + ".json")) ? Path.Combine(dir, name + ".json") : null;
            UserPresetSet set;
            try
            {
                set = UserPresets.Load(presets, directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }

            foreach (UserPreset p in set.Of(category))
            {
                if (oldFile is null && p.Preset.Name == name)
                {
                    oldFile = p.File;
                    break;
                }
            }

            // 未列出的文件（父预设缺失等）照 delete 的规则按文件找，改名只动文件名与 name，不需要父预设。
            if (oldFile is null)
            {
                oldFile = Find(dir, category, name, out bool ambiguous);
                if (ambiguous)
                {
                    return Fail(request, "InvalidArgument", "Several user preset files have this name: " + name);
                }
            }

            if (oldFile is null)
            {
                return Fail(request, "InvalidArgument", "User preset does not exist: " + name);
            }

            if (UserPresetRequests.SystemClash(presets, category, newName) is { } system)
            {
                return Fail(request, "InvalidArgument", "A system " + UserPresets.Subdirectory(category) + " preset is named " + system);
            }

            if (string.Equals(name, newName, StringComparison.Ordinal))
            {
                return Ok(request);
            }

            oldFile = OnDisk(oldFile);
            string oldStem = Path.GetFileNameWithoutExtension(oldFile);
            bool caseOnly = string.Equals(oldStem, newName, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && File.Exists(newFile))
            {
                return Fail(request, "InvalidArgument", "User preset already exists: " + newName);
            }

            // 与 save 相同：目录里另有只差大小写的文件时拒绝（原版 rename 不查，这里补上）。
            foreach (string f in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
            {
                string stem = Path.GetFileNameWithoutExtension(f);
                if (!string.Equals(stem, oldStem, StringComparison.Ordinal)
                    && (string.Equals(stem, newName, StringComparison.OrdinalIgnoreCase) || string.Equals(NameOf(f), newName, StringComparison.OrdinalIgnoreCase)))
                {
                    return Fail(request, "InvalidArgument", "Another user preset file has this name (ignoring case): " + Path.GetFileName(f));
                }
            }

            try
            {
                if (ReadUserFile(oldFile) is not { } json)
                {
                    return Fail(request, "InvalidArgument", "Not a user preset file (\"from\":\"User\"): " + oldFile);
                }

                json["name"] = newName;
                string idKey = UserPresets.SettingsIdKey(category);
                if (json.ContainsKey(idKey))
                {
                    json[idKey] = newName;
                }

                var moves = new List<(string From, string To, byte[] Content)> { (oldFile, newFile, SaveText(json)) };
                string oldInfo = Path.ChangeExtension(oldFile, ".info");
                string newInfo = Path.ChangeExtension(newFile, ".info");
                if (File.Exists(oldInfo))
                {
                    if (!caseOnly && File.Exists(newInfo))
                    {
                        return Fail(request, "InvalidArgument", "User preset already exists: " + newName);
                    }

                    moves.Add((oldInfo, newInfo, File.ReadAllBytes(oldInfo)));
                }

                MoveAll(moves);
                return Ok(request);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(request, "IoError", e.Message);
            }
        })));
    }

    /// <summary>patch 找文件，与 rename 同一套规则：<c>&lt;name&gt;.json</c>；不在时取 <c>user-presets</c> 列出的同名预设的文件；再不然按文件内 name 找（<see cref="Find"/>）。</summary>
    private static string? Locate(VendorPresets presets, string directory, PresetCategory category, string name, out bool ambiguous)
    {
        ambiguous = false;
        string dir = Path.Combine(directory, UserPresets.Subdirectory(category));
        string direct = Path.Combine(dir, name + ".json");
        if (File.Exists(direct))
        {
            return OnDisk(direct);
        }

        foreach (UserPreset p in UserPresets.Load(presets, directory).Of(category))
        {
            if (p.Preset.Name == name)
            {
                return p.File;
            }
        }

        return Find(dir, category, name, out ambiguous);
    }

    /// <summary>
    /// The file of the user preset named <paramref name="name"/> without the vendor (delete): first file in ordinal order that passes the vendor-free
    /// load checks (<see cref="UserPresets.NameIfLoadable"/>) with that name. Without the vendor checks the listed one of several such files is not
    /// known, so <paramref name="ambiguous"/> is set and nothing is returned.
    /// </summary>
    private static string? Find(string dir, PresetCategory category, string name, out bool ambiguous)
    {
        ambiguous = false;
        if (!Directory.Exists(dir))
        {
            return null;
        }

        string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
        StableSort.Sort(files, StringComparer.Ordinal);
        string? found = null;
        foreach (string f in files)
        {
            if (UserPresets.NameIfLoadable(category, f) == name)
            {
                if (found is not null)
                {
                    ambiguous = true;
                    return null;
                }

                found = f;
            }
        }

        return found;
    }

    /// <summary>
    /// <paramref name="file"/> as the directory lists it: on a case-insensitive file system <c>foo.json</c> may be stored as <c>Foo.json</c>.
    /// An exact entry wins; else the single entry equal ignoring case; else the path unchanged.
    /// </summary>
    private static string OnDisk(string file)
    {
        string dir = Path.GetDirectoryName(file)!;
        string leaf = Path.GetFileName(file);
        string? match = null;
        int matches = 0;
        foreach (string f in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            string l = Path.GetFileName(f);
            if (string.Equals(l, leaf, StringComparison.Ordinal))
            {
                return f;
            }

            if (string.Equals(l, leaf, StringComparison.OrdinalIgnoreCase))
            {
                match = f;
                matches++;
            }
        }

        return matches == 1 ? match! : file;
    }

    private static string NameOf(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(WithoutBom(File.ReadAllBytes(file)));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out JsonElement n)
                && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } s)
            {
                return s;
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
        }

        return Path.GetFileNameWithoutExtension(file);
    }

    private static ReadOnlyMemory<byte> WithoutBom(byte[] bytes) =>
        bytes.AsMemory(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0);

    private static JsonObject? ReadUserFile(string file) => ParseUserFile(File.ReadAllBytes(file));

    private static JsonObject? ParseUserFile(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(WithoutBom(bytes).Span) is JsonObject o && o["from"] is JsonValue v && v.TryGetValue(out string? from) && from == "User" ? o : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The original's <c>Preset::save</c> layout: keys in order, one tab per level, trailing newline.</summary>
    private static byte[] SaveText(JsonObject json)
    {
        var keys = new List<string>();
        foreach (KeyValuePair<string, JsonNode?> kv in json)
        {
            keys.Add(kv.Key);
        }

        string[] sorted = [.. keys];
        StableSort.Sort(sorted, StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, SaveFormat))
        {
            w.WriteStartObject();
            foreach (string k in sorted)
            {
                w.WritePropertyName(k);
                if (json[k] is { } node)
                {
                    node.WriteTo(w);
                }
                else
                {
                    w.WriteNullValue();
                }
            }

            w.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    /// <summary>
    /// Replaces each <c>From</c> by <c>To</c> with <c>Content</c>, all or nothing: new files are written under temporary names, old files are parked
    /// under temporary names and the new ones moved in; on any failure the moved-in files are removed and the parked ones put back.
    /// Parked copies are deleted only after every move succeeded. Works for case-only renames on case-insensitive file systems.
    /// </summary>
    private static void MoveAll(List<(string From, string To, byte[] Content)> moves)
    {
        var done = new List<(string From, string To, string Parked)>();
        var fresh = new List<string>();
        try
        {
            foreach ((string from, string to, byte[] content) in moves)
            {
                string tmp = Path.Combine(Path.GetDirectoryName(to)!, ".rename-" + Guid.NewGuid().ToString("N") + ".tmp");
                fresh.Add(tmp);
                File.WriteAllBytes(tmp, content);
            }

            for (int i = 0; i < moves.Count; i++)
            {
                (string from, string to, _) = moves[i];
                string parked = Path.Combine(Path.GetDirectoryName(from)!, ".rename-" + Guid.NewGuid().ToString("N") + ".old");
                File.Move(from, parked);
                done.Add((from, to, parked));
                File.Move(fresh[i], to);
                fresh[i] = string.Empty;
            }
        }
        catch
        {
            for (int i = done.Count - 1; i >= 0; i--)
            {
                (string from, string to, string parked) = done[i];
                if (File.Exists(parked))
                {
                    if (File.Exists(to) && fresh[i].Length == 0)
                    {
                        File.Delete(to);
                    }

                    File.Move(parked, from);
                }
            }

            foreach (string f in fresh)
            {
                if (f.Length != 0)
                {
                    File.Delete(f);
                }
            }

            throw;
        }

        foreach ((_, _, string parked) in done)
        {
            File.Delete(parked);
        }
    }
}
