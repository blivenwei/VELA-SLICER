using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Mdl.Svg;

/// <summary>原生 SVG 解析（nanosvg，Lix 3bd21e04 <c>deps_src</c> 副本）经垫片 <c>snsvg</c> 调用，只做原版的 <c>nsvgParseFromFile(path, "mm", 96)</c>
/// 与"是否填充"的判定。原生库缺失时 <see cref="Available"/> 为 false（<c>E-SVG-NATIVE</c>）。</summary>
internal static partial class NativeSvg
{
    /// <summary>成功。</summary>
    internal const int Ok = 0;

    /// <summary><c>nsvgParse</c> 返回空（原版 "import svg failed: could not open svg."）。</summary>
    internal const int ParseFailed = 1;

    /// <summary>没有图形（原版 "import svg failed: could not parse imported svg data."）。</summary>
    internal const int NoShapes = 2;

    private const string Library = "snsvg";

    private static readonly Lazy<bool> s_available = new(Probe);

    /// <summary>垫片版本串（与 build-native-svg.sh 的 ABI 印记、Cli 的 SnSvgAbi 同一行）。</summary>
    internal const string Version = "snsvg 1: nanosvg lix-3bd21e04";

    /// <summary>原生库可用（<c>snsvg_version</c> 为 <see cref="Version"/>）。进程内首次使用时探测一次。</summary>
    internal static bool Available => s_available.Value;

    private static bool Probe()
    {
        try
        {
            return Marshal.PtrToStringAnsi(snsvg_version()) == Version;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    [LibraryImport(Library)]
    private static unsafe partial int snsvg_parse(byte* data, long len, out IntPtr blob, out long blobLength);

    [LibraryImport(Library)]
    private static partial void snsvg_free(IntPtr buffer);

    [LibraryImport(Library)]
    private static partial IntPtr snsvg_version();

    /// <summary>nanosvg 的一个图形：原版判定的"填充"、<c>strokeWidth</c>（已乘图形变换的平均缩放）与各路径的点（x, y 平铺，单精度，1 + 3k 个点）。</summary>
    internal sealed record Shape(bool Filled, float StrokeWidth, IReadOnlyList<float[]> Paths);

    /// <summary>解析整份 SVG。返回 <see cref="Ok"/> 时 <paramref name="shapes"/> 按 nanosvg 的图形次序；其他返回值时为空。</summary>
    internal static unsafe int Parse(byte[] data, out List<Shape> shapes)
    {
        ArgumentNullException.ThrowIfNull(data);
        shapes = [];
        int rc;
        IntPtr blob;
        long length;
        fixed (byte* d = data)
        {
            rc = snsvg_parse(d, data.Length, out blob, out length);
        }

        try
        {
            if (rc != Ok)
            {
                return rc;
            }

            var span = new ReadOnlySpan<byte>((void*)blob, checked((int)length));
            int at = 0;
            int count = ReadInt(span, ref at);
            for (int s = 0; s < count; s++)
            {
                bool filled = ReadInt(span, ref at) != 0;
                float stroke = ReadFloat(span, ref at);
                int pathCount = ReadInt(span, ref at);
                var paths = new List<float[]>(pathCount);
                for (int p = 0; p < pathCount; p++)
                {
                    int npts = ReadInt(span, ref at);
                    var pts = new float[checked(2 * npts)];
                    for (int i = 0; i < pts.Length; i++)
                    {
                        pts[i] = ReadFloat(span, ref at);
                    }

                    paths.Add(pts);
                }

                shapes.Add(new Shape(filled, stroke, paths));
            }

            return rc;
        }
        finally
        {
            if (blob != IntPtr.Zero)
            {
                snsvg_free(blob);
            }
        }
    }

    private static int ReadInt(ReadOnlySpan<byte> span, ref int at)
    {
        int v = BinaryPrimitives.ReadInt32LittleEndian(span[at..]);
        at += 4;
        return v;
    }

    private static float ReadFloat(ReadOnlySpan<byte> span, ref int at)
    {
        float v = BinaryPrimitives.ReadSingleLittleEndian(span[at..]);
        at += 4;
        return v;
    }
}
