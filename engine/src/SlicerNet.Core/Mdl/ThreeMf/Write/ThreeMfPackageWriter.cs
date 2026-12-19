using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// owned 3MF 写出器核心：按部件策略表生成条目，没有策略认领的源条目逐字节拷贝，
/// 最后汇总生成 <c>[Content_Types].xml</c> 与各 <c>.rels</c>。先写目标目录中的临时文件，可选校验，再原子改名覆盖目标。
/// 条目时间、属性、压缩级别同 <see cref="ThreeMfWriter"/>；不写当前时间、主机名、用户名或路径。
/// </summary>
public static class ThreeMfPackageWriter
{
    private const string ContentTypesName = "[Content_Types].xml";
    private const string RootRelsName = "_rels/.rels";
    private const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static readonly KeyValuePair<string, string>[] FixedDefaults =
    [
        new("rels", "application/vnd.openxmlformats-package.relationships+xml"),
        new("model", "application/vnd.ms-package.3dmanufacturing-3dmodel+xml"),
        new("png", "image/png"),
        new("gcode", "text/x.gcode"),
    ];

    /// <summary>
    /// 写出 <paramref name="state"/> 到 <paramref name="targetPath"/>。<paramref name="verify"/> 在改名前以临时文件路径调用，返回 false 即放弃。
    /// 任何失败删除临时文件、目标不动，抛 <see cref="ThreeMfWriteException"/>（调用方映射为 IoError）。
    /// <paramref name="replaceExisting"/> 为 false 时目标已存在即失败、不覆盖（owned 文件要求新路径）。
    /// <paramref name="stageAsThreeMf"/> 为 true 时临时文件照原版取 <c>.&lt;名&gt;.saving-&lt;随机&gt;.3mf</c>（扩展名为 .3mf，工程载入可直接重开它），否则为
    /// <c>.&lt;文件名&gt;.&lt;随机&gt;.writing</c>。
    /// <paramref name="compression"/> 为各条目的压缩级别：缺省 <c>Optimal</c>（用户保存、导出）；owned 文件传 <c>Fastest</c>。
    /// </summary>
    public static void Write(DocumentState state, GeneratorIdentity generator, string targetPath, PartPolicyTable policies, Func<string, bool>? verify = null,
        bool replaceExisting = true, bool stageAsThreeMf = false, CompressionLevel compression = CompressionLevel.Optimal) =>
        Write(state, generator, targetPath, policies, verify, replaceExisting, stageAsThreeMf, compression, System.Threading.CancellationToken.None);

    /// <summary>
    /// 同上，另带取消（同一条写出路径，只多一个令牌）：<paramref name="cancel"/> 在每个条目之前、网格条目每个部件与每 4096 个顶点 /
    /// 三角形处、缓存命中的子模型每 1 MiB 处检查，取消抛 <see cref="OperationCanceledException"/>，临时文件删掉、目标不动。
    /// <paramref name="use"/> 为 <see cref="PackageUse.EngineOnly"/> 时（只由本引擎读回的包）部件按子模型自带编号、由本库的 zip 写出器写、子模型经
    /// <see cref="SubModelCache"/>（D-PERF-010）；缺省 <see cref="PackageUse.Export"/> 照原版的写法。
    /// </summary>
    public static void Write(DocumentState state, GeneratorIdentity generator, string targetPath, PartPolicyTable policies, Func<string, bool>? verify,
        bool replaceExisting, bool stageAsThreeMf, CompressionLevel compression, System.Threading.CancellationToken cancel, PackageUse use = PackageUse.Export)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentException.ThrowIfNullOrEmpty(targetPath);
        ArgumentNullException.ThrowIfNull(policies);

        string full;
        string temp;
        try
        {
            full = Path.GetFullPath(targetPath);
            // 临时文件名带随机后缀、独占新建：不截断、不删除别人的文件。
            temp = Path.Combine(Path.GetDirectoryName(full)!, stageAsThreeMf
                ? "." + Path.GetFileNameWithoutExtension(full) + ".saving-" + Guid.NewGuid().ToString("N") + ".3mf"
                : "." + Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N") + ".writing");
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ThreeMfWriteException("invalid target path", e);
        }

        bool created = false;
        try
        {
            WriteFile(state, generator, temp, policies, ref created, compression, use, cancel);
            cancel.ThrowIfCancellationRequested();
            if (verify is not null && !verify(temp))
            {
                throw new ThreeMfWriteException("written package failed verification");
            }

            File.Move(temp, full, overwrite: replaceExisting);
        }
        catch (ImportException e)
        {
            throw new ThreeMfWriteException("source package changed or unreadable while copying " + (e.Error.PartPath ?? "an entry") + ": " + e.Error.Code, e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            throw new ThreeMfWriteException("3MF could not be written: " + e.Message, e);
        }
        finally
        {
            DeleteCreated(created, temp);
        }
    }

    /// <summary>
    /// 写出 <paramref name="state"/> 到调用方给的新路径 <paramref name="path"/>（独占新建，已存在即失败；不经临时文件、不改名）：
    /// 工程全量保存的暂存由应用指定、由写出器新建。失败时删掉自己建的半成品，抛 <see cref="ThreeMfWriteException"/>。
    /// </summary>
    public static void WriteFreshFile(DocumentState state, GeneratorIdentity generator, string path, PartPolicyTable policies)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(policies);

        bool created = false;
        bool done = false;
        try
        {
            WriteFile(state, generator, path, policies, ref created, CompressionLevel.Optimal, PackageUse.Export, default);
            done = true;
        }
        catch (ImportException e)
        {
            throw new ThreeMfWriteException("source package changed or unreadable while copying " + (e.Error.PartPath ?? "an entry") + ": " + e.Error.Code, e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or ArgumentException or NotSupportedException)
        {
            throw new ThreeMfWriteException("3MF could not be written: " + e.Message, e);
        }
        finally
        {
            DeleteCreated(created && !done, path);
        }
    }

    private static void WriteFile(DocumentState state, GeneratorIdentity generator, string path, PartPolicyTable policies, ref bool created,
        CompressionLevel compression, PackageUse use, System.Threading.CancellationToken cancel)
    {
        SourcePackage? source = state.Source is { } src ? SourcePackage.Open(src) : null;
        var context = new PackageWriteContext(state, generator, source) { Cancel = cancel, Use = use, Compression = compression };
        foreach (IPartPolicy p in policies.Policies)
        {
            p.Write(context);
        }

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        created = true;
        WritePackage(fs, context, source, policies, compression);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>删掉本次建出的文件；删不掉不掩盖原错误（名字带随机后缀或由调用方清理）。</summary>
    private static void DeleteCreated(bool created, string path)
    {
        try
        {
            if (created && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    internal static bool IsWriterOwned(string name)
    {
        string f = PartNames.FoldAscii(name);
        return f == "[content_types].xml" || (f.EndsWith(".rels", StringComparison.Ordinal) && (f.StartsWith("_rels/", StringComparison.Ordinal) || f.Contains("/_rels/", StringComparison.Ordinal)));
    }

    private static void WritePackage(Stream output, PackageWriteContext context, SourcePackage? source, PartPolicyTable policies, CompressionLevel compression)
    {
        // 拷贝集合：源条目中既非写出器自有、又无策略认领、名字不与生成的条目重复者（按中央目录序）。
        var produced = new HashSet<string>(StringComparer.Ordinal);
        foreach (ProducedEntry e in context.Entries)
        {
            produced.Add(PartNames.FoldAscii(e.Name));
        }

        if (context.Final is { } final)
        {
            produced.Add(PartNames.FoldAscii(final.Name));
        }

        var copied = new List<ZipEntry>();
        var copiedNames = new HashSet<string>(StringComparer.Ordinal);
        if (source is not null)
        {
            foreach (ZipEntry e in source.Entries)
            {
                string f = PartNames.FoldAscii(e.Name);
                if (IsWriterOwned(e.Name) || produced.Contains(f) || policies.Claimant(e.Name) is not null || !copiedNames.Add(f))
                {
                    continue;
                }

                copied.Add(e);
            }
        }

        var present = new HashSet<string>(produced, StringComparer.Ordinal);
        present.UnionWith(copiedNames);
        List<PackageRelationship> rels = [.. context.Relationships];
        if (source is not null)
        {
            rels.AddRange(source.CarriedRelationships(copiedNames, present));
        }

        byte[] contentTypes = ContentTypes(context, source, copied);
        List<(string Name, byte[] Bytes)> relFiles = RelationshipFiles(rels);

        // 每个条目边写边算未压缩字节的 SHA-256（包封印）；最终条目在其余条目全部写完之后按这张表生成、写在最后。
        var written = new List<(string Name, byte[] Sha256)>();
        System.Threading.CancellationToken cancel = context.Cancel;
        IEntrySink sink = context.Use == PackageUse.EngineOnly ? new OwnSink(output, compression, cancel) : new ArchiveSink(output, compression);
        try
        {
            void Add(string name, Action<Stream> write, List<(string Name, byte[] Sha256)>? hashes, Func<long>? sizeHint = null, SubModelCache.Key? key = null)
            {
                EntryHook?.Invoke(name);
                cancel.ThrowIfCancellationRequested(); // 每个条目之前查取消
                sink.Add(name, write, hashes, sizeHint, key);
            }

            Add(ContentTypesName, s => s.Write(contentTypes), written, () => contentTypes.LongLength);
            foreach ((string name, byte[] bytes) in relFiles)
            {
                Add(name, s => s.Write(bytes), written, () => bytes.LongLength);
            }

            foreach (ProducedEntry e in context.Entries)
            {
                Add(e.Name, e.Write, written, e.SizeHint, e.CacheKey);
            }

            foreach (ZipEntry e in copied)
            {
                Add(e.Name, s => source!.CopyTo(e, s), written, () => e.UncompressedSize);
            }

            if (context.Final is { } last)
            {
                byte[] bytes = last.Produce(written);
                Add(last.Name, s => s.Write(bytes), null, () => bytes.LongLength);
            }

            sink.Finish();
        }
        finally
        {
            sink.Dispose();
        }
    }

    internal static Action<string>? EntryHook { get; set; }

    /// <summary>条目写进包的两种方式：<see cref="ZipArchive"/>（导出）与本库的 zip 写出器（引擎自读）。<paramref name="hashes"/> 非 null 时记下未压缩字节的 SHA-256。</summary>
    private interface IEntrySink : IDisposable
    {
        public void Add(string name, Action<Stream> write, List<(string Name, byte[] Sha256)>? hashes, Func<long>? sizeHint, SubModelCache.Key? key);

        public void Finish();
    }

    private sealed class ArchiveSink(Stream output, CompressionLevel compression) : IEntrySink
    {
        private readonly ZipArchive zip = new(output, ZipArchiveMode.Create, leaveOpen: true);

        public void Add(string name, Action<Stream> write, List<(string Name, byte[] Sha256)>? hashes, Func<long>? sizeHint, SubModelCache.Key? key)
        {
            ZipArchiveEntry z = zip.CreateEntry(name, compression);
            z.LastWriteTime = ThreeMfWriter.EntryTime;
            z.ExternalAttributes = 0;
            using Stream dst = z.Open();
            Hashed(dst, write, name, hashes);
        }

        public void Finish()
        {
            // 中央目录在释放时写出。
        }

        public void Dispose() => zip.Dispose();
    }

    /// <summary>
    /// 本库的 zip 写出器（D-PERF-010 4.3）。带缓存键的条目先查 <see cref="SubModelCache"/>：命中则原样写入压缩字节（按 1 MiB 分块、每块之前查取消），
    /// 否则流式生成、压缩，同时收下压缩字节（不超过缓存单条上限），写完记入缓存；取消或失败时不记。
    /// 未压缩大小的估计达到 2 GiB 的条目预留 Zip64。
    /// </summary>
    private sealed class OwnSink(Stream output, CompressionLevel compression, System.Threading.CancellationToken cancel) : IEntrySink
    {
        private const long Zip64Threshold = 1L << 31;

        private readonly ZipWriter zip = new(output, ThreeMfWriter.EntryTime);

        public void Add(string name, Action<Stream> write, List<(string Name, byte[] Sha256)>? hashes, Func<long>? sizeHint, SubModelCache.Key? key)
        {
            SubModelCache.Claim? claim = null;
            if (key is not null && SubModelCache.TryGetOrClaim(key, cancel, out SubModelCache.Entry hit, out claim))
            {
                zip.AddCompressed(name, hit.Crc, hit.Length, hit.CompressedLength, hit.Chunks, hit.LastChunkLength, cancel);
                hashes?.Add((name, (byte[])hit.Sha256.Clone())); // 副本：回调改动收到的摘要不影响缓存
                return;
            }

            try
            {
                bool reserve = sizeHint is not null && sizeHint() >= Zip64Threshold;
                ChunkCapture? capture = key is null || compression == CompressionLevel.NoCompression ? null : new ChunkCapture(SubModelCache.Budget / 2);
                byte[]? sha = null;
                ZipWriter.Written w = zip.Add(name, compression, reserve, s => sha = Hashed(s, write, name, hashes ?? (key is null ? null : [])), capture);
                if (key is not null && capture is { Abandoned: false } && sha is not null)
                {
                    capture.Seal();
                    SubModelCache.Put(key, new SubModelCache.Entry(capture.Chunks, capture.LastChunkLength, capture.Length, w.Crc, w.Length, (byte[])sha.Clone()));
                }
            }
            finally
            {
                SubModelCache.Release(claim);
            }
        }

        public void Finish() => zip.Finish();

        public void Dispose()
        {
            // 输出由调用方释放。
        }
    }

    /// <summary>经 SHA-256 写一个条目；<paramref name="hashes"/> 为 null 时不算，返回 null。</summary>
    private static byte[]? Hashed(Stream dst, Action<Stream> write, string name, List<(string Name, byte[] Sha256)>? hashes)
    {
        if (hashes is null)
        {
            write(dst);
            return null;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var hashing = new HashingStream(dst, hash))
        {
            write(hashing);
        }

        byte[] sha = hash.GetHashAndReset();
        hashes.Add((name, sha));
        return sha;
    }

    private sealed class HashingStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            hash.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            ReadOnlySpan<byte> one = [value];
            Write(one);
        }
    }

    /// <summary>内容类型：原版恒写的四个缺省 → 策略登记 → 拷贝条目在源包中用到的缺省与覆盖（同扩展名先到者为准）。</summary>
    private static byte[] ContentTypes(PackageWriteContext context, SourcePackage? source, List<ZipEntry> copied)
    {
        var defaults = new List<KeyValuePair<string, string>>();
        var seenExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddDefault(string ext, string type)
        {
            if (seenExt.Add(ext))
            {
                defaults.Add(new(ext, type));
            }
        }

        foreach (KeyValuePair<string, string> d in FixedDefaults)
        {
            AddDefault(d.Key, d.Value);
        }

        foreach (KeyValuePair<string, string> d in context.Defaults)
        {
            AddDefault(d.Key, d.Value);
        }

        var overrides = new List<KeyValuePair<string, string>>();
        var seenPart = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> o in context.Overrides)
        {
            if (seenPart.Add(PartNames.FoldAscii(o.Key)))
            {
                overrides.Add(o);
            }
        }

        if (source is not null)
        {
            foreach (ZipEntry e in copied)
            {
                if (source.OverrideFor(e.Name) is { } ov && seenPart.Add(PartNames.FoldAscii("/" + e.Name)))
                {
                    overrides.Add(new("/" + e.Name, ov));
                }

                string ext = Path.GetExtension(e.Name).TrimStart('.');
                if (ext.Length > 0 && source.DefaultFor(ext) is { } dt)
                {
                    AddDefault(ext, dt);
                }
            }
        }

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<Types xmlns=\"").Append(ContentTypesNs).Append("\">\n");
        foreach (KeyValuePair<string, string> d in defaults)
        {
            sb.Append(" <Default Extension=\"").Append(XmlText.Escape(d.Key)).Append("\" ContentType=\"").Append(XmlText.Escape(d.Value)).Append("\"/>\n");
        }

        foreach (KeyValuePair<string, string> o in overrides)
        {
            sb.Append(" <Override PartName=\"").Append(XmlText.Escape(o.Key)).Append("\" ContentType=\"").Append(XmlText.Escape(o.Value)).Append("\"/>\n");
        }

        sb.Append("</Types>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>按源部件分组写关系文件，形如原版〔Lix bbs_3mf.cpp〕。组内按登记次序；Id 缺省或与组内已有的冲突时取下一个空闲的 <c>rel-N</c>。根关系文件在前，其余按条目名序。</summary>
    private static List<(string, byte[])> RelationshipFiles(List<PackageRelationship> rels)
    {
        var groups = new SortedDictionary<string, List<PackageRelationship>>(StringComparer.Ordinal);
        foreach (PackageRelationship r in rels)
        {
            string file = RelsPathFor(r.SourcePart);
            if (!groups.TryGetValue(file, out List<PackageRelationship>? list))
            {
                groups[file] = list = [];
            }

            list.Add(r);
        }

        var files = new List<(string, byte[])>();
        if (groups.TryGetValue(RootRelsName, out List<PackageRelationship>? root))
        {
            files.Add((RootRelsName, RelsBytes(root)));
        }

        foreach (KeyValuePair<string, List<PackageRelationship>> g in groups)
        {
            if (g.Key != RootRelsName)
            {
                files.Add((g.Key, RelsBytes(g.Value)));
            }
        }

        return files;
    }

    private static byte[] RelsBytes(List<PackageRelationship> list)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var ids = new string?[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Id is { Length: > 0 } id && used.Add(id))
            {
                ids[i] = id;
            }
        }

        int n = 1;
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<Relationships xmlns=\"").Append(Opc.RelsNs).Append("\">\n");
        for (int i = 0; i < list.Count; i++)
        {
            string? id = ids[i];
            while (id is null)
            {
                string candidate = "rel-" + XmlText.Number(n++);
                if (used.Add(candidate))
                {
                    id = candidate;
                }
            }

            sb.Append(" <Relationship Target=\"").Append(XmlText.Escape(list[i].Target)).Append("\" Id=\"").Append(XmlText.Escape(id))
                .Append("\" Type=\"").Append(XmlText.Escape(list[i].Type)).Append("\"/>\n");
        }

        sb.Append("</Relationships>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    internal static string RelsPathFor(string? part)
    {
        if (part is null)
        {
            return RootRelsName;
        }

        int slash = part.LastIndexOf('/');
        return slash < 0 ? "_rels/" + part + ".rels" : part[..(slash + 1)] + "_rels/" + part[(slash + 1)..] + ".rels";
    }

    /// <summary>关系文件名 → 其源部件（包根为 null）；不是关系文件返回 false。</summary>
    internal static bool TrySourceOfRels(string relsName, out string? part)
    {
        part = null;
        if (PartNames.FoldAscii(relsName) == RootRelsName)
        {
            return true;
        }

        int marker = relsName.LastIndexOf("_rels/", StringComparison.OrdinalIgnoreCase);
        if (marker < 0 || (marker > 0 && relsName[marker - 1] != '/') || !relsName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string file = relsName[(marker + "_rels/".Length)..^".rels".Length];
        if (file.Length == 0 || file.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        part = relsName[..marker] + file;
        return true;
    }
}

internal sealed class SourcePackage
{
    private readonly MemorySource data;
    private readonly Dictionary<string, (ZipEntry Entry, long Before)> byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> defaults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> overrides = new(StringComparer.Ordinal);

    private SourcePackage(MemorySource data, List<ZipEntry> entries)
    {
        this.data = data;
        Entries = entries;
        var names = new List<string>(entries.Count);
        long total = 0;
        foreach (ZipEntry e in entries)
        {
            byName.TryAdd(PartNames.FoldAscii(e.Name), (e, total));
            total += e.UncompressedSize;
            names.Add(e.Name);
        }

        Names = names;
    }

    public List<ZipEntry> Entries { get; }

    public IReadOnlyList<string> Names { get; }

    public static SourcePackage Open(DocumentSource src)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(src.Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ThreeMfWriteException("source 3MF could not be read", e);
        }

        if (bytes.LongLength != src.Length || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), src.Sha256Hex, StringComparison.Ordinal))
        {
            throw new ThreeMfWriteException("source 3MF changed since import");
        }

        var source = new MemorySource(bytes);
        var entries = new List<ZipEntry>();
        foreach (ZipEntry e in ZipDirectory.Read(source).Entries)
        {
            if (!e.IsDirectory)
            {
                entries.Add(e);
            }
        }

        var pkg = new SourcePackage(source, entries);
        pkg.ReadContentTypes();
        return pkg;
    }

    public bool TryRead(string name, out byte[] bytes)
    {
        bytes = [];
        if (!byName.TryGetValue(PartNames.FoldAscii(name.TrimStart('/')), out (ZipEntry Entry, long Before) hit))
        {
            return false;
        }

        try
        {
            using var src = new ZipEntryStream(data, hit.Entry, ZipLimits.Default, hit.Before, ThreeMfImporter.IsModel(hit.Entry.Name));
            bytes = src.ReadAllBytes();
            return true;
        }
        catch (ImportException e)
        {
            throw new ThreeMfWriteException("source entry unreadable: " + name + " (" + e.Error.Code + ")", e);
        }
    }

    public void CopyTo(ZipEntry e, Stream dst)
    {
        long before = byName.TryGetValue(PartNames.FoldAscii(e.Name), out (ZipEntry Entry, long Before) hit) ? hit.Before : 0;
        using var src = new ZipEntryStream(data, e, ZipLimits.Default, before, ThreeMfImporter.IsModel(e.Name));
        src.CopyTo(dst, 64 * 1024);
    }

    public string? DefaultFor(string extension) => defaults.TryGetValue(extension, out string? t) ? t : null;

    public string? OverrideFor(string name) => overrides.TryGetValue(PartNames.FoldAscii("/" + name), out string? t) ? t : null;

    /// <summary>沿用源包中指向拷贝条目的关系：源部件仍在新包中（或为包根），目标是被拷贝的条目。保留原 Id 与原目标串。</summary>
    public IEnumerable<PackageRelationship> CarriedRelationships(HashSet<string> copied, HashSet<string> present)
    {
        var result = new List<PackageRelationship>();
        foreach (ZipEntry e in Entries)
        {
            if (!ThreeMfPackageWriter.TrySourceOfRels(e.Name, out string? part))
            {
                continue;
            }

            if (part is not null && !present.Contains(PartNames.FoldAscii(part)))
            {
                continue;
            }

            byte[] bytes;
            if (!TryRead(e.Name, out bytes))
            {
                continue;
            }

            List<Relationship> rels;
            try
            {
                rels = Opc.ReadRels(new XmlGuardStream(new MemoryStream(bytes), e.Name), e.Name, bytes.LongLength + 1);
            }
            catch (ImportException)
            {
                continue; // 源关系文件坏了：不沿用，按策略登记的生成
            }

            foreach (Relationship r in rels)
            {
                string? t = Opc.Resolve(part, r.Target);
                if (t is not null && copied.Contains(PartNames.FoldAscii(t)))
                {
                    result.Add(new PackageRelationship(part, r.Target, r.Type, r.Id, Carried: true));
                }
            }
        }

        return result;
    }

    private void ReadContentTypes()
    {
        if (!TryRead("[Content_Types].xml", out byte[] bytes))
        {
            return;
        }

        try
        {
            using XmlReader r = XmlReaderFactory.Create(new XmlGuardStream(new MemoryStream(bytes), "[Content_Types].xml"), bytes.LongLength + 1, new NameTable());
            while (r.Read())
            {
                if (r.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                string? type = r.GetAttribute("ContentType");
                if (type is null)
                {
                    continue;
                }

                if (r.LocalName == "Default" && r.GetAttribute("Extension") is { } ext)
                {
                    defaults.TryAdd(ext, type);
                }
                else if (r.LocalName == "Override" && r.GetAttribute("PartName") is { } pn)
                {
                    overrides.TryAdd(PartNames.FoldAscii(pn.StartsWith('/') ? pn : "/" + pn), type);
                }
            }
        }
        catch (Exception e) when (e is XmlException or ImportException)
        {
            defaults.Clear();
            overrides.Clear();
        }
    }
}
