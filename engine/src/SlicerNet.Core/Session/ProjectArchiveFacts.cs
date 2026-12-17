using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using SlicerNet.Core.Mdl.ThreeMf;

namespace SlicerNet.Core.Session;

/// <summary>工程源包的一项（摘要 <c>assets[]</c>）：包内路径、解压后字节数与 SHA-256（小写十六进制）。</summary>
public sealed record ProjectAsset(string RelativePath, long ByteLength, string Sha256);

/// <summary>工程内嵌预设（摘要 <c>embeddedPresets[]</c>）：名、Preset::Type、读入后的键值。</summary>
public sealed record ProjectEmbeddedPreset(string Name, int Type, ImmutableSortedDictionary<string, string> Config);

/// <summary>工程源包里摘要要的事实：存档清单、内嵌预设、模型元数据（<c>metadata</c>）与生成程序（<c>vendor</c>）。</summary>
public sealed record ProjectArchiveFacts(
    ImmutableArray<ProjectAsset> Assets,
    ImmutableArray<ProjectEmbeddedPreset> EmbeddedPresets,
    ImmutableSortedDictionary<string, string> MetadataItems,
    string ModelName,
    string Description,
    string License,
    string ModelId,
    string CountryCode,
    long CadRecipeBytes,
    bool IsBbl,
    bool IsOrca,
    string FileVersion)
{
    /// <summary>model_settings.config 盘记录的 identify_id：(object_id 资源号, instance_id) → identify_id（没有该项时为 0）。</summary>
    public ImmutableDictionary<(int Resource, int Instance), ulong> IdentifyIds { get; init; } = ImmutableDictionary<(int, int), ulong>.Empty;

    public static ProjectArchiveFacts Empty { get; } = new([], [], ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal),
        string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0, false, false, "0.0.0.0");

    internal const int TypePrint = 1, TypeFilament = 3, TypePrinter = 5;

    public static ProjectArchiveFacts Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            (long Length, string Sha256, byte[]? Bytes)?[] precomputed = InventoryParallel(path, zip.Entries);
            var assets = ImmutableArray.CreateBuilder<ProjectAsset>();
            var embedded = ImmutableArray.CreateBuilder<ProjectEmbeddedPreset>();
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            long cad = 0;
            for (int index = 0; index < zip.Entries.Count; index++)
            {
                ZipArchiveEntry e = zip.Entries[index];
                string name = e.FullName.Replace('\\', '/');
                entries.TryAdd(name, e);
                if (name.EndsWith('/'))
                {
                    continue; // 目录项不进清单
                }

                // 清单的长度与摘要边读边算；只有内嵌预设（小文件）留下字节解析。
                int type = EmbeddedType(name);
                (long length, string sha, byte[]? bytes) = precomputed[index] ?? Inventory(e, keep: type != 0);
                assets.Add(new ProjectAsset(name, length, sha));

                // 原版按包内次序逐项认文件：CAD 配方与内嵌预设（名不分大小写）。
                if ((name.Equals("Metadata/orca_cad.bin", StringComparison.OrdinalIgnoreCase) || name.Equals("Metadata/SnapOrca_cad.bin", StringComparison.OrdinalIgnoreCase))
                    && length > 0)
                {
                    cad = length;
                }
                else if (type != 0)
                {
                    AddEmbedded(embedded, bytes!, type);
                }
            }

            ModelInfo info = ReadModelInfo(entries);
            ImmutableDictionary<(int, int), ulong> identify = ReadIdentifyIds(entries);
            return new ProjectArchiveFacts(assets.ToImmutable(), embedded.ToImmutable(), info.Items.ToImmutable(), info.Get("Title"), info.Get("Description"),
                info.Get("License"), info.ModelId, info.Region, cad, info.IsBbl, info.IsOrca, info.FileVersion)
            {
                IdentifyIds = identify,
            };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or XmlException)
        {
            return Empty;
        }
    }

    /// <summary>只读内嵌预设的名与类型（读工程时选预设用，不建清单）：与 <see cref="Read"/> 的 <see cref="EmbeddedPresets"/> 相同的认法；读不成时为空。</summary>
    public static ImmutableArray<ProjectEmbeddedPreset> ReadEmbeddedPresets(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            var embedded = ImmutableArray.CreateBuilder<ProjectEmbeddedPreset>();
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                string name = e.FullName.Replace('\\', '/');
                if (!name.EndsWith('/') && EmbeddedType(name) is var type and not 0)
                {
                    AddEmbedded(embedded, ReadAll(e), type);
                }
            }

            return embedded.ToImmutable();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>内嵌预设文件的预设类型（工艺、耗材、打印机）；不是内嵌预设时为 0。</summary>
    internal static int EmbeddedType(string name) =>
        name.StartsWith("Metadata/process_settings_", StringComparison.OrdinalIgnoreCase) ? TypePrint
        : name.StartsWith("Metadata/filament_settings_", StringComparison.OrdinalIgnoreCase) ? TypeFilament
        : name.StartsWith("Metadata/machine_settings_", StringComparison.OrdinalIgnoreCase) ? TypePrinter
        : 0;

    /// <summary>
    /// 各条目的长度与 SHA-256（内嵌预设另留字节）先并行算好（每个线程各开一份只读的包），供 <see cref="Read"/> 按包内次序取用：结果与逐项读出的相同；
    /// 哪项没算成（读失败、包对不上）就留 null，由 <see cref="Read"/> 照原样在该项逐项读，失败与否、失败在哪一项都同逐项读。
    /// </summary>
    private static (long Length, string Sha256, byte[]? Bytes)?[] InventoryParallel(string path, System.Collections.ObjectModel.ReadOnlyCollection<ZipArchiveEntry> entries)
    {
        var result = new (long, string, byte[]?)?[entries.Count];
        int workers = Math.Min(Mdl.ThreeMf.ThreeMfImporter.ReadWorkers, entries.Count);
        if (workers < 2)
        {
            return result;
        }

        var names = new string[entries.Count];
        var order = new int[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            names[i] = entries[i].FullName;
            order[i] = i;
        }

        long[] sizes = new long[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            sizes[i] = entries[i].CompressedLength;
        }

        Collections.StableSort.Sort(order, Comparer<int>.Create((a, b) => sizes[b].CompareTo(sizes[a])));
        int next = -1;
        var tasks = new System.Threading.Tasks.Task[workers];
        for (int w = 0; w < workers; w++)
        {
            tasks[w] = System.Threading.Tasks.Task.Run(() =>
            {
                ZipArchive? own = null;
                try
                {
                    own = ZipFile.OpenRead(path);
                    if (own.Entries.Count != names.Length)
                    {
                        return;
                    }

                    for (int k = System.Threading.Interlocked.Increment(ref next); k < order.Length; k = System.Threading.Interlocked.Increment(ref next))
                    {
                        int i = order[k];
                        ZipArchiveEntry e = own.Entries[i];
                        string name = e.FullName.Replace('\\', '/');
                        if (e.FullName != names[i] || name.EndsWith('/'))
                        {
                            continue;
                        }

                        try
                        {
                            result[i] = Inventory(e, keep: EmbeddedType(name) != 0);
                        }
#pragma warning disable CA1031 // 没算成的项由 Read 照原样逐项读（失败在那里照原样得出）
                        catch (Exception)
#pragma warning restore CA1031
                        {
                        }
                    }
                }
#pragma warning disable CA1031 // 同上：打不开就全部留给逐项读
                catch (Exception)
#pragma warning restore CA1031
                {
                }
                finally
                {
                    own?.Dispose();
                }
            });
        }

        System.Threading.Tasks.Task.WaitAll(tasks);
        return result;
    }

    private static (long Length, string Sha256, byte[]? Bytes) Inventory(ZipArchiveEntry e, bool keep)
    {
        using Stream s = e.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using MemoryStream? kept = keep ? new MemoryStream() : null;
        byte[] buffer = new byte[81920];
        long length = 0;
        int n;
        while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            kept?.Write(buffer, 0, n);
            length += n;
        }

        return (length, Convert.ToHexStringLower(hash.GetHashAndReset()), kept?.ToArray());
    }

    private static byte[] ReadAll(ZipArchiveEntry e)
    {
        using Stream s = e.Open();
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    /// <summary>
    /// 内嵌预设一项：空文件、JSON 读不成的跳过；照 load_from_json 读入（元字段、handle_legacy 丢掉的键不进配置，原版不认的键丢弃，值读不成换成该键缺省）；名取 print_settings_id /
    /// filament_settings_id 第一项 / printer_settings_id，没有该键的跳过。
    /// </summary>
    internal static void AddEmbedded(ImmutableArray<ProjectEmbeddedPreset>.Builder into, byte[] bytes, int type)
    {
        List<KeyValuePair<string, string>>? pairs;
        try
        {
            ReadOnlyMemory<byte> json = bytes.AsMemory();
            if (json.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                json = json[3..]; // nlohmann 跳过 UTF-8 BOM
            }

            pairs = bytes.Length == 0 ? null : DocumentImport.ParseSettingsJson(json);
        }
        catch (System.Text.Json.JsonException)
        {
            pairs = null; // 原版 load_from_json 报 reason 时跳过该文件
        }

        if (pairs is null)
        {
            return;
        }

        ImmutableSortedDictionary<string, string>.Builder config = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in pairs)
        {
            if (SessionConfig.JsonMetaKeys.Contains(kv.Key) || Mdl.ThreeMf.Write.ProjectSettingsWriteback.LegacyDropped(kv.Key))
            {
                continue;
            }

            string key = kv.Key;
            string value = key == "different_settings_to_system" ? Mdl.ThreeMf.Write.ProjectSettingsWriteback.RewriteDifferentSettingsValue(kv.Value) : kv.Value;
            // handle_legacy 的改名与按值改写，同工程配置的读法。
            if (Config.ConfigTables.RewriteLegacy(key, value) is { } legacy)
            {
                if (legacy.Key.Length == 0)
                {
                    continue;
                }

                (key, value) = (legacy.Key, legacy.Text);
            }

            if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
            {
                continue;
            }

            if (NativeOptionCodec.TryCanonicalize(key, value, out string canonical, out _)
                || NativeOptionCodec.TryCanonicalize(key, spec.Default, out canonical, out _))
            {
                config[key] = canonical;
            }
        }

        string nameKey = type switch { TypePrint => "print_settings_id", TypeFilament => "filament_settings_id", _ => "printer_settings_id" };
        if (!config.TryGetValue(nameKey, out string? named))
        {
            return;
        }

        string name = named;
        if (type == TypeFilament)
        {
            if (!NativeOptionCodec.TryGetSpec(nameKey, out NativeOptionSpec s) || !NativeOptionCodec.TryParseItems(s, named, out string[] items) || items.Length == 0)
            {
                return;
            }

            name = items[0];
        }

        into.Add(new ProjectEmbeddedPreset(name, type, config.ToImmutable()));
    }

    private static ImmutableDictionary<(int, int), ulong> ReadIdentifyIds(Dictionary<string, ZipArchiveEntry> entries)
    {
        var map = ImmutableDictionary.CreateBuilder<(int, int), ulong>();
        if (!entries.TryGetValue("Metadata/model_settings.config", out ZipArchiveEntry? e))
        {
            return map.ToImmutable();
        }

        var doc = new XmlDocument { XmlResolver = null };
        using (var r = XmlReader.Create(new MemoryStream(ReadAll(e)), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore }))
        {
            doc.Load(r);
        }

        foreach (XmlNode plate in doc.SelectNodes("/config/plate")!)
        {
            foreach (XmlNode inst in plate.ChildNodes)
            {
                if (inst.LocalName != "model_instance")
                {
                    continue;
                }

                var meta = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (XmlNode m in inst.ChildNodes)
                {
                    if (m.LocalName == "metadata" && m.Attributes?["key"]?.Value is { } k)
                    {
                        meta[k] = m.Attributes["value"]?.Value ?? string.Empty;
                    }
                }

                if (meta.TryGetValue("object_id", out string? o) && meta.TryGetValue("instance_id", out string? i)
                    && int.TryParse(o, NumberStyles.Integer, CultureInfo.InvariantCulture, out int resource)
                    && int.TryParse(i, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                {
                    map[(resource, index)] = meta.TryGetValue("identify_id", out string? id) && ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v) ? v : 0;
                }
            }
        }

        return map.ToImmutable();
    }

    private sealed class ModelInfo
    {
        public ImmutableSortedDictionary<string, string>.Builder Items { get; } = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

        public string ModelId { get; set; } = string.Empty;

        public string Region { get; set; } = string.Empty;

        public bool IsBbl { get; set; }

        public bool IsOrca { get; set; }

        public string FileVersion { get; set; } = "0.0.0.0";

        public string Get(string key) => Items.TryGetValue(key, out string? v) ? v : string.Empty;
    }

    /// <summary>
    /// 主模型文件的 metadata：每个 <c>metadata</c> 元素按名记入（没有 name 属性时沿用上一个名）；model_id、Region 另记；Application 以 BambuStudio- / Snapmaker_Orca- 开
    /// 头时为 BBL 文件（认法同 <c>PlateOrigin.IsHomeProject</c>）、取其后版本，OrcaSlicer 读得成版本时为 BBL 且以它为文件版本；包关系里的 cover-thumbnail-small / middle 不覆盖已有项地记为 Thumbnail_Small /
    /// Thumbnail_Middle。
    /// </summary>
    private static ModelInfo ReadModelInfo(Dictionary<string, ZipArchiveEntry> entries)
    {
        var info = new ModelInfo();
        string? start = null, small = null, middle = null;
        if (entries.TryGetValue("_rels/.rels", out ZipArchiveEntry? rels))
        {
            using var r = XmlReader.Create(new MemoryStream(ReadAll(rels)), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            while (r.Read())
            {
                if (r.NodeType != XmlNodeType.Element || r.Name != "Relationship")
                {
                    continue;
                }

                string target = r.GetAttribute("Target") ?? string.Empty, type = r.GetAttribute("Type") ?? string.Empty;
                bool vendor = type.StartsWith("http://schemas.bambulab.com/", StringComparison.Ordinal) || type.StartsWith("http://schemas.snapmaker.com/", StringComparison.Ordinal);
                if (type.StartsWith("http://schemas.microsoft.com/3dmanufacturing/", StringComparison.Ordinal) && type.EndsWith("3dmodel", StringComparison.Ordinal))
                {
                    start ??= target;
                }
                else if (vendor && type.EndsWith("cover-thumbnail-middle", StringComparison.Ordinal))
                {
                    middle = target;
                }
                else if (vendor && type.EndsWith("cover-thumbnail-small", StringComparison.Ordinal))
                {
                    small = target;
                }
            }
        }

        // 关系目标是 URI（`%23` 即 `#`）：照 Mdl 读模型时的解法（Opc.Resolve，百分号解码）找条目，否则含 `#`、空格等的主模型名读不到 metadata。
        string root = (start is null ? null : Opc.Resolve(null, start)) ?? "3D/3dmodel.model";
        string? orca = null, application = null;
        if (entries.TryGetValue(root, out ZipArchiveEntry? model))
        {
            using Stream modelStream = model.Open();
            using var r = XmlReader.Create(modelStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            string current = string.Empty;
            // ReadElementContentAsString 已把读位推到下一节点（紧挨着的下一个 metadata 也在内），此时不再 Read，免得跳过它。
            bool pending = r.Read();
            while (pending)
            {
                if (r.NodeType != XmlNodeType.Element || r.Name != "metadata")
                {
                    pending = r.Read();
                    continue;
                }

                string? name = r.GetAttribute("name");
                if (!string.IsNullOrEmpty(name))
                {
                    current = name;
                }

                string text;
                if (r.IsEmptyElement)
                {
                    text = string.Empty;
                    pending = r.Read();
                }
                else
                {
                    text = r.ReadElementContentAsString();
                    pending = !r.EOF;
                }

                if (current.Length == 0)
                {
                    continue;
                }

                switch (current)
                {
                    case "model_id":
                        info.ModelId = text;
                        break;
                    case "Region":
                        info.Region = text;
                        break;
                    case "Application":
                        application = text;
                        if (text.StartsWith("BambuStudio-", StringComparison.Ordinal) || text.StartsWith("Snapmaker_Orca-", StringComparison.Ordinal))
                        {
                            info.IsBbl = true;
                        }

                        break;
                    case "OrcaSlicer":
                        orca = text;
                        if (Semver.TryParse(text, out _))
                        {
                            info.IsBbl = true;
                        }

                        break;
                }

                info.Items[current] = text;
            }
        }

        if (!string.IsNullOrEmpty(small))
        {
            info.Items.TryAdd("Thumbnail_Small", small);
        }

        if (!string.IsNullOrEmpty(middle))
        {
            info.Items.TryAdd("Thumbnail_Middle", middle);
        }

        // 文件版本：OrcaSlicer 读得成时用它（isOrca），否则 Application 的版本，都没有时为零版本。
        if (orca is not null && Semver.TryParse(orca, out string? ov))
        {
            info.IsOrca = true;
            info.FileVersion = ov!;
        }
        else if (application is not null)
        {
            string? tail = application.StartsWith("BambuStudio-", StringComparison.Ordinal) ? application[12..]
                : application.StartsWith("Snapmaker_Orca-", StringComparison.Ordinal) ? application[15..] : null;
            if (tail is not null && Semver.TryParse(tail, out string? av))
            {
                info.FileVersion = av!;
            }
        }

        return info;
    }

    /// <summary>
    /// 原版 <c>Semver::parse</c> + <c>to_string</c>：只许数字、字母与 <c>. - +</c>，至多 255 字节；先割出 +元数据、再割出 -预发布；版本段以 . 分 2–4 段（第 4 段并入补丁号，补丁 ×
    /// 100 + 第 4 段）；写成 主.次.(补丁/100).(补丁%100)[-预发布][+元数据]。
    /// </summary>
    internal static class Semver
    {
        public static bool TryParse(string text, out string? formatted)
        {
            formatted = null;
            if (Encoding.UTF8.GetByteCount(text) > 255)
            {
                return false;
            }

            foreach (char c in text)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+'))
                {
                    return false;
                }
            }

            string buf = text;
            string? meta = null, pre = null;
            int plus = buf.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0)
            {
                meta = buf[(plus + 1)..];
                buf = buf[..plus];
            }

            int dash = buf.IndexOf('-', StringComparison.Ordinal);
            if (dash >= 0)
            {
                pre = buf[(dash + 1)..];
                buf = buf[..dash];
            }

            long major = 0, minor = 0, patch = 0;
            int index = 0;
            string? slice = buf;
            while (slice is not null && index++ < 4)
            {
                int next = slice.IndexOf('.', StringComparison.Ordinal);
                string part = next < 0 ? slice : slice[..next];
                if (part.Length > 50)
                {
                    return false;
                }

                // strtol：前导数字读成值，其后须正好到段尾。
                int digits = 0;
                while (digits < part.Length && char.IsAsciiDigit(part[digits]))
                {
                    digits++;
                }

                if (digits != part.Length)
                {
                    return false;
                }

                long value = digits == 0 ? 0 : long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : long.MaxValue;
                int iv = (int)Math.Min(value, int.MaxValue);
                switch (index)
                {
                    case 1: major = iv; break;
                    case 2: minor = iv; break;
                    case 3: patch = iv; break;
                    case 4: patch = unchecked((int)((patch * 100) + iv)); break;
                }

                slice = next < 0 ? null : slice[(next + 1)..];
            }

            if (index is not (2 or 3 or 4))
            {
                return false;
            }

            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch / 100}.{patch % 100}");
            if (pre is not null)
            {
                sb.Append('-').Append(pre);
            }

            if (meta is not null)
            {
                sb.Append('+').Append(meta);
            }

            formatted = sb.ToString();
            return true;
        }
    }
}
