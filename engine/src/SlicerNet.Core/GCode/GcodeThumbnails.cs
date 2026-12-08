using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.GCode;

/// <summary>调用方给的一张 G-code 缩略图：PNG 字节与其 IHDR 宽高。</summary>
public sealed record GcodeThumbnail(int Width, int Height, byte[] Png);

/// <summary>写进文件的一个缩略图块：宽、高与 PNG 的 base64 文本。</summary>
public sealed record GcodeThumbnailBlock(int Width, int Height, string Base64);

/// <summary>
/// G-code 缩略图块。原版由界面按配置 <c>thumbnails</c> 逐项渲染、libslic3r 写块（Snapmaker Orca 2.4.1 GCode.cpp、Thumbnails.cpp make_and_check_thumbnail_list）；
/// 本引擎不渲染，图由调用方给出（应用按同一配置渲染），这里只按配置的次序挑出尺寸相符的 PNG 写块。
/// </summary>
public static class GcodeThumbnails
{
    /// <summary>base64 每行最多字符数（原版 Thumbnails.hpp max_row_length = 78）。</summary>
    public const int RowLength = 78;

    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>读 PNG 签名与首个 IHDR 块的宽高；不是 PNG 或宽高不在 1..8192 时返回 false。</summary>
    public static bool TryReadPngSize(ReadOnlySpan<byte> png, out int width, out int height)
    {
        width = height = 0;
        if (png.Length < 33 || !png[..8].SequenceEqual(Signature) || BinaryPrimitives.ReadUInt32BigEndian(png[8..]) != 13 || !png.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        uint w = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        uint h = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        if (w is < 1 or > 8192 || h is < 1 or > 8192)
        {
            return false;
        }

        width = (int)w;
        height = (int)h;
        return true;
    }

    /// <summary>
    /// 配置 <c>thumbnails</c> 的条目：以 <c>,</c> 分项，每项 <c>宽x高[/格式]</c>，宽高在 (0, 1000) 内，缺格式为 PNG，格式不分大小写。
    /// 原版宽高按浮点读、渲染时取整；这里按整数部分。不合的项不列（原版有界面回调时整次导出失败；本引擎只少写该项并发 W-GC-007，已知差异）。
    /// </summary>
    public static List<(int Width, int Height, string Format)> Parse(string? text)
    {
        var list = new List<(int, int, string)>();
        if (string.IsNullOrEmpty(text))
        {
            return list;
        }

        foreach (string item in text.Split(','))
        {
            int x = item.IndexOf('x', StringComparison.Ordinal);
            if (x <= 0)
            {
                continue;
            }

            string rest = item[(x + 1)..];
            int slash = rest.IndexOf('/', StringComparison.Ordinal);
            string heightText = slash < 0 ? rest : rest[..slash];
            string format = slash < 0 ? "PNG" : rest[(slash + 1)..].Split('/')[0];
            if (format.Length == 0)
            {
                format = "PNG";
            }

            if (!double.TryParse(item[..x].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double w)
                || !double.TryParse(heightText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double h)
                || !(w > 0 && w < 1000 && h > 0 && h < 1000) || (int)w < 1 || (int)h < 1)
            {
                continue;
            }

            list.Add(((int)w, (int)h, format.ToUpperInvariant()));
        }

        return list;
    }

    /// <summary>
    /// 按配置次序挑出要写的块：PNG 项取给出的图中宽高相同的第一张。<paramref name="complete"/> 为配置要求的每一项都写了
    /// （配置为空时为 true）；为 false 时调用方发 W-GC-007。
    /// </summary>
    public static IReadOnlyList<GcodeThumbnailBlock> Select(string? thumbnailsText, IReadOnlyList<GcodeThumbnail> supplied, out bool complete)
    {
        ArgumentNullException.ThrowIfNull(supplied);
        var blocks = new List<GcodeThumbnailBlock>();
        complete = string.IsNullOrWhiteSpace(thumbnailsText);
        if (complete)
        {
            return blocks;
        }

        List<(int Width, int Height, string Format)> wanted = Parse(thumbnailsText);
        complete = wanted.Count > 0 && wanted.Count == thumbnailsText!.Split(',').Length;
        foreach ((int w, int h, string format) in wanted)
        {
            GcodeThumbnail? picture = null;
            if (format == "PNG")
            {
                foreach (GcodeThumbnail t in supplied)
                {
                    if (t.Width == w && t.Height == h)
                    {
                        picture = t;
                        break;
                    }
                }
            }

            if (picture is null)
            {
                complete = false;
                continue;
            }

            blocks.Add(new GcodeThumbnailBlock(w, h, Convert.ToBase64String(picture.Png)));
        }

        return blocks;
    }
}
