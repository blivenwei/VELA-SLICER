using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Mdl.Zip;
using System.Text.RegularExpressions;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 工程保存的两类部件：
/// <list type="bullet">
/// <item><c>Metadata/project_settings.config</c>：给了 <see cref="ProjectSettings"/> 时写它，否则照常从源包拷贝。</item>
/// <item>盘缩略图 <c>Metadata/plate_N.png</c> 与 <c>plate_N_small.png</c>：给了图的盘写该图并派生小图（<see cref="PngThumbnail"/>）；
/// 没给的盘沿用源包中的这两个条目，源包也没有就不写。有图的盘在 model_settings 记 <c>thumbnail_file</c>；
/// 盘 1 有图时包根关系照原版指向它（缩略图、中图、小图）〔Lix bbs_3mf.cpp〕。</item>
/// </list>
/// </summary>
public sealed partial class ProjectFileParts : ModelSettingsSection, IPartPolicy
{
    public const string ProjectSettingsEntry = "Metadata/project_settings.config";

    private const string ThumbnailRel = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/thumbnail";
    private const string MiddleRel = "http://schemas.snapmaker.com/package/2026/cover-thumbnail-middle";
    private const string SmallRel = "http://schemas.snapmaker.com/package/2026/cover-thumbnail-small";

    private readonly Dictionary<int, (byte[] Png, byte[] Small)> thumbnails = [];
    private readonly HashSet<int> withPicture = [];
    private readonly IReadOnlyDictionary<int, string>? sourcePictures;
    private readonly HashSet<int> picturesWithSmall = [];
    private readonly IReadOnlyDictionary<int, int>? plateImagesFrom;
    private readonly Dictionary<int, List<string>> plateImages = [];

    private static readonly (string Prefix, string Key)[] PlateImageKinds =
        [("Metadata/plate_no_light_", "thumbnail_no_light_file"), ("Metadata/top_", "top_file"), ("Metadata/pick_", "pick_file")];

    /// <param name="projectSettings">project_settings.config 的全部字节；null 时从源包拷贝。</param>
    /// <param name="plateThumbnails">盘下标（从 0 起）→ 盘图 PNG 与派生的小图 PNG。</param>
    /// <param name="sourcePictures">
    /// 没给图的盘沿用源包哪个条目（盘下标 → 源包中该盘记录的 <c>thumbnail_file</c>，小图为同名加 <c>_small</c>）；null 时按盘下标取同号的
    /// <c>plate_N.png</c>（模型模式）。工程模式按盘记录取：盘序或盘数变过时图仍跟着原来的盘〔RC2 project_save.inc：盘图来自载入时指向的源包〕。
    /// </param>
    /// <param name="plateImagesFrom">
    /// 全量保存：盘下标 → 源包中该盘的序号 N（从 1 起）；该盘源包有 <c>plate_no_light_N</c> / <c>top_N</c> / <c>pick_N.png</c> 时照写为本盘的同类条目并记入
    /// model_settings〔RC2 project_full_save.inc；Lix bbs_3mf.cpp〕。null 时不认领这些条目（由 <see cref="ProjectArtefactParts"/> 处理）。
    /// </param>
    public ProjectFileParts(byte[]? projectSettings, IReadOnlyDictionary<int, (byte[] Png, byte[] Small)> plateThumbnails,
        IReadOnlyDictionary<int, string>? sourcePictures = null, IReadOnlyDictionary<int, int>? plateImagesFrom = null)
    {
        ArgumentNullException.ThrowIfNull(plateThumbnails);
        ProjectSettings = projectSettings;
        this.sourcePictures = sourcePictures;
        this.plateImagesFrom = plateImagesFrom;
        foreach (KeyValuePair<int, (byte[], byte[])> kv in plateThumbnails)
        {
            thumbnails[kv.Key] = kv.Value;
        }
    }

    public byte[]? ProjectSettings { get; }

    public string Name => "project-files";

    public bool Claims(string entryName)
    {
        string f = PartNames.FoldAscii(entryName);
        return (ProjectSettings is not null && f == PartNames.FoldAscii(ProjectSettingsEntry)) || PlateThumbnail().IsMatch(f)
            || (plateImagesFrom is not null && IsPlateImage(f));
    }

    /// <summary>折叠为小写 ASCII 的条目名是盘的无光图、顶视图或拾取图。</summary>
    internal static bool IsPlateImage(string folded) => PlateImage().IsMatch(folded);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ProjectSettings is not null)
        {
            context.AddEntry(ProjectSettingsEntry, ProjectSettings);
        }

        int plates = context.PlateMembers.Count;
        for (int p = 0; p < plates; p++)
        {
            string big = "Metadata/plate_" + (p + 1).ToString(CultureInfo.InvariantCulture) + ".png";
            string small = "Metadata/plate_" + (p + 1).ToString(CultureInfo.InvariantCulture) + "_small.png";
            if (thumbnails.TryGetValue(p, out (byte[] Png, byte[] Small) t))
            {
                context.AddEntry(big, t.Png);
                context.AddEntry(small, t.Small);
                withPicture.Add(p);
                continue;
            }

            // 没给图：沿用源包的（本策略认领了这些名字，须自己再登记）。
            string? fromBig = big, fromSmall = small;
            if (sourcePictures is not null)
            {
                fromBig = sourcePictures.TryGetValue(p, out string? named) && named.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? named : null;
                fromSmall = fromBig is null ? null : fromBig[..^4] + "_small.png";
            }

            if (fromBig is not null && context.TryReadSourceEntry(fromBig, out byte[] oldBig))
            {
                context.AddEntry(big, oldBig);
                withPicture.Add(p);
                if (context.TryReadSourceEntry(fromSmall!, out byte[] oldSmall))
                {
                    context.AddEntry(small, oldSmall);
                    picturesWithSmall.Add(p);
                }
            }
        }

        for (int p = 0; plateImagesFrom is not null && p < plates; p++)
        {
            if (!plateImagesFrom.TryGetValue(p, out int from))
            {
                continue;
            }

            foreach ((string prefix, string key) in PlateImageKinds)
            {
                if (context.TryReadSourceEntry(prefix + from.ToString(CultureInfo.InvariantCulture) + ".png", out byte[] image))
                {
                    context.AddEntry(prefix + (p + 1).ToString(CultureInfo.InvariantCulture) + ".png", image);
                    (plateImages.TryGetValue(p, out List<string>? keys) ? keys : plateImages[p] = []).Add(key);
                }
            }
        }

        if (withPicture.Contains(0))
        {
            context.AddRelationship(null, "Metadata/plate_1.png", ThumbnailRel, "rel-2");
            context.AddRelationship(null, "Metadata/plate_1.png", MiddleRel, "rel-4");
            if (thumbnails.ContainsKey(0) || (sourcePictures is null ? context.SourceEntryNames.Contains("Metadata/plate_1_small.png") : picturesWithSmall.Contains(0)))
            {
                context.AddRelationship(null, "Metadata/plate_1_small.png", SmallRel, "rel-5");
            }
        }
    }

    public override IEnumerable<KeyValuePair<string, string>> PlateMetadata(PackageWriteContext context, int plateIndex)
    {
        if (withPicture.Contains(plateIndex))
        {
            yield return new("thumbnail_file", "Metadata/plate_" + (plateIndex + 1).ToString(CultureInfo.InvariantCulture) + ".png");
        }

        if (plateImages.TryGetValue(plateIndex, out List<string>? keys))
        {
            foreach ((string prefix, string key) in PlateImageKinds)
            {
                if (keys.Contains(key))
                {
                    yield return new(key, prefix + (plateIndex + 1).ToString(CultureInfo.InvariantCulture) + ".png");
                }
            }
        }
    }

    [GeneratedRegex("^metadata/plate_[0-9]+(_small)?\\.png$")]
    private static partial Regex PlateThumbnail();

    [GeneratedRegex("^metadata/(plate_no_light_[0-9]+|top_[0-9]+|pick_[0-9]+)\\.png$")]
    private static partial Regex PlateImage();
}
