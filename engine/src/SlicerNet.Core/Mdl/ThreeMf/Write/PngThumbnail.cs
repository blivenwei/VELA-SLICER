using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>盘缩略图（应用传入 PNG，本引擎不渲染）：读 8 位 RGBA、非隔行的 PNG，按原版的方法派生 128 × 128 小图〔Lix bbs_3mf.cpp _add_thumbnail_file_to_archive：每格取 (宽/128)
/// × (高/128) 块的整数平均〕，再写成 PNG。</summary>
public static class PngThumbnail
{
    public const int SmallSize = 128;

    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>文件头是否为 PNG 签名。</summary>
    public static bool HasSignature(ReadOnlySpan<byte> data) => data.Length >= Signature.Length && data[..Signature.Length].SequenceEqual(Signature);

    /// <summary>解出 RGBA 像素；不是 8 位 RGBA 非隔行 PNG、或数据坏了时返回 false。</summary>
    public static bool TryDecodeRgba(byte[] png, out int width, out int height, out byte[] pixels)
    {
        width = height = 0;
        pixels = [];
        if (!HasSignature(png))
        {
            return false;
        }

        using var idat = new MemoryStream();
        int at = Signature.Length;
        bool header = false;
        while (at + 8 <= png.Length)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            if (length > int.MaxValue || at + 12 + (long)length > png.Length)
            {
                return false;
            }

            string type = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
            ReadOnlySpan<byte> body = png.AsSpan(at + 8, (int)length);
            if (type == "IHDR")
            {
                if (length != 13)
                {
                    return false;
                }

                width = (int)BinaryPrimitives.ReadUInt32BigEndian(body);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                // 8 位、颜色类型 6（RGBA）、压缩 0、滤波 0、不隔行。
                if (body[8] != 8 || body[9] != 6 || body[10] != 0 || body[11] != 0 || body[12] != 0 || width <= 0 || height <= 0 || width > 8192 || height > 8192)
                {
                    return false;
                }

                header = true;
            }
            else if (type == "IDAT")
            {
                idat.Write(body);
            }
            else if (type == "IEND")
            {
                break;
            }

            at += 12 + (int)length;
        }

        if (!header)
        {
            return false;
        }

        int stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        try
        {
            idat.Position = 0;
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            int read = 0;
            while (read < raw.Length)
            {
                int n = z.Read(raw, read, raw.Length - read);
                if (n == 0)
                {
                    return false;
                }

                read += n;
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }

        pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            byte filter = raw[y * (stride + 1)];
            ReadOnlySpan<byte> src = raw.AsSpan((y * (stride + 1)) + 1, stride);
            Span<byte> dst = pixels.AsSpan(y * stride, stride);
            ReadOnlySpan<byte> up = y > 0 ? pixels.AsSpan((y - 1) * stride, stride) : default;
            for (int x = 0; x < stride; x++)
            {
                int a = x >= 4 ? dst[x - 4] : 0;
                int b = y > 0 ? up[x] : 0;
                int c = x >= 4 && y > 0 ? up[x - 4] : 0;
                int p = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => -1,
                };
                if (p < 0)
                {
                    return false;
                }

                dst[x] = (byte)(src[x] + p);
            }
        }

        return true;
    }

    public static bool TrySmall(int width, int height, byte[] pixels, out byte[] small)
    {
        small = [];
        int sw = width / SmallSize;
        int sh = height / SmallSize;
        if (sw == 0 || sh == 0)
        {
            return false;
        }

        small = new byte[SmallSize * SmallSize * 4];
        for (int i = 0; i < sh * SmallSize; i += sh)
        {
            for (int j = 0; j < sw * SmallSize; j += sw)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int m = 0; m < sh; m++)
                {
                    for (int n = 0; n < sw; n++)
                    {
                        int k = 4 * (((i + m) * width) + j + n);
                        r += pixels[k];
                        g += pixels[k + 1];
                        b += pixels[k + 2];
                        a += pixels[k + 3];
                    }
                }

                int o = 4 * ((i / sw * SmallSize) + (j / sh));
                if (o + 3 >= small.Length)
                {
                    continue;
                }

                small[o] = (byte)Math.Clamp(r / sw / sh, 0, 255);
                small[o + 1] = (byte)Math.Clamp(g / sw / sh, 0, 255);
                small[o + 2] = (byte)Math.Clamp(b / sw / sh, 0, 255);
                small[o + 3] = (byte)Math.Clamp(a / sw / sh, 0, 255);
            }
        }

        return true;
    }

    /// <summary>8 位 RGBA PNG（每行滤波 0，zlib 缺省压缩）。</summary>
    public static byte[] EncodeRgba(int width, int height, byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        int stride = width * 4;
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int y = 0; y < height; y++)
            {
                z.WriteByte(0);
                z.Write(pixels, y * stride, stride);
            }
        }

        using var png = new MemoryStream();
        png.Write(Signature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", raw.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] body)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(four, (uint)body.Length);
        s.Write(four);
        byte[] t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(body);
        uint crc = Crc32(t, 0xFFFFFFFFu);
        crc = Crc32(body, crc) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(four, crc);
        s.Write(four);
    }

    private static uint Crc32(ReadOnlySpan<byte> data, uint crc)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return crc;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
