using System;
using System.IO;
using System.IO.Compression;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 3MF 写出：内置 <see cref="ZipArchive"/>（Create 模式，可寻址输出流），
/// 条目顺序同原包中央目录、目录条目不写；每个条目 LastWriteTime 为同一常量、外部属性 0、Deflate Optimal。
/// 解析过的模型部件重新序列化（<see cref="ModelSerializer"/>）；<c>Metadata/project_settings.config</c> 照原版回写（<see cref="Write.ProjectSettingsWriteback"/>）；其余条目从源包重新解压、经计数与 CRC 校验后逐字节写入，
/// 源读不到或 CRC 不符报 E-IO。不写入当前时间、主机名、用户名或路径。
/// </summary>
public static class ThreeMfWriter
{
    /// <summary>固定的条目时间（T-ZIP 实测值，秒为偶数，DOS 时间无损）。</summary>
    public static readonly DateTimeOffset EntryTime = new(2026, 1, 2, 3, 4, 6, TimeSpan.Zero);

    private const CompressionLevel Level = CompressionLevel.Optimal;

    /// <summary>照原版回写的工程配置条目。</summary>
    internal const string ProjectSettingsEntry = "Metadata/project_settings.config";

    /// <summary>写出到可寻址流。失败时返回错误（不写出部分包由调用方的原子落盘保证）。</summary>
    public static ImportError? TryWrite(Scene scene, Stream output)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanSeek)
        {
            throw new ArgumentException("output stream must be seekable (ADR-009 8.1)", nameof(output));
        }

        PackageLayout package = scene.Package ?? throw new ArgumentException("scene has no source package (only 3MF scenes can be written)", nameof(scene));
        try
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            var buffer = new byte[64 * 1024];
            foreach ((ZipEntry e, Xml.XElem? model, long before) in package.Entries)
            {
                ZipArchiveEntry z = zip.CreateEntry(e.Name, Level);
                z.LastWriteTime = EntryTime;
                z.ExternalAttributes = 0;
                using Stream dst = z.Open();
                if (model is not null)
                {
                    dst.Write(ModelSerializer.Serialize(model));
                    continue;
                }

                using var src = new ZipEntryStream(package.Source, e, package.Limits, before, ThreeMfImporter.IsModel(e.Name));
                if (string.Equals(e.Name, ProjectSettingsEntry, StringComparison.Ordinal))
                {
                    using var whole = new MemoryStream();
                    src.CopyTo(whole);
                    dst.Write(Write.ProjectSettingsWriteback.Apply(whole.ToArray()));
                    continue;
                }

                int n;
                while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dst.Write(buffer, 0, n);
                }
            }

            return null;
        }
        catch (ImportException ex)
        {
            return new ImportError(MdlCodes.Io, ex.Error.PartPath, null, "source package changed or unreadable while copying " + (ex.Error.PartPath ?? "an entry") + ": " + ex.Error.Code);
        }
    }
}
