using System;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Mdl.Drc;

/// <summary>原生 Draco 解码（draco 1.5.7）经垫片 <c>sndraco</c> 调用，函数体即原版 <c>load_drc</c> 的解码与校验。原生库缺失、架构不符或符号缺失时 <see cref="Available"/> 为
/// false（<c>.drc</c> 报 <c>E-DRC-NATIVE</c>，不做托管移植）。</summary>
internal static partial class NativeDraco
{
    /// <summary>成功。</summary>
    internal const int Ok = 0;

    /// <summary>不是三角网格（点云或几何类型读不出）。</summary>
    internal const int NotMesh = 1;

    /// <summary>解码失败。</summary>
    internal const int DecodeFailed = 2;

    /// <summary>没有 POSITION 属性。</summary>
    internal const int NoPosition = 3;

    /// <summary>顶点位置转换为 3 个 float 失败。</summary>
    internal const int BadPosition = 4;

    /// <summary>面的点号或映射后的属性值序号越界。</summary>
    internal const int BadIndex = 5;

    /// <summary>解码成功但三角形数超过上限，或顶点数超出 int 数组（托管侧判，不复制）。</summary>
    internal const int LimitExceeded = -1;

    private const string Library = "sndraco";

    private static readonly Lazy<bool> s_available = new(Probe);

    /// <summary>垫片版本串（与 build-native-draco.sh 的 ABI 印记、Cli 的 SnDracoAbi 同一行）。</summary>
    internal const string Version = "sndraco 1: draco 1.5.7";

    /// <summary>原生库可用（<c>sndraco_version</c> 为 <see cref="Version"/>）。进程内首次使用时探测一次。</summary>
    internal static bool Available => s_available.Value;

    private static bool Probe()
    {
        try
        {
            return Marshal.PtrToStringAnsi(sndraco_version()) == Version;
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
    private static unsafe partial int sndraco_decode(byte* data, long len, out IntPtr xyz, out long nv, out IntPtr tri, out long nf);

    [LibraryImport(Library)]
    private static partial void sndraco_free(IntPtr buffer);

    [LibraryImport(Library)]
    private static partial IntPtr sndraco_version();

    /// <summary>
    /// 解码整份 <c>.drc</c>。返回 <see cref="Ok"/> 时 <paramref name="xyz"/> 为按属性值序号排列的 float 顶点（x,y,z 平铺，不合并），
    /// <paramref name="triangles"/> 为属性值序号三元组；其他返回值时两者为空数组。<paramref name="faceCount"/> 为解码出的三角形数
    /// （超过 <paramref name="maxTriangles"/> 或顶点数超出 int 数组时返回 <see cref="LimitExceeded"/>）。
    /// </summary>
    internal static unsafe int Decode(byte[] data, long maxTriangles, out float[] xyz, out int[] triangles, out long faceCount)
    {
        ArgumentNullException.ThrowIfNull(data);
        int rc;
        IntPtr pv;
        IntPtr pf;
        long nv;
        long nf;
        fixed (byte* d = data)
        {
            rc = sndraco_decode(d, data.Length, out pv, out nv, out pf, out nf);
        }

        faceCount = rc == Ok ? nf : 0;
        try
        {
            if (rc == Ok && (nf > maxTriangles || nf > Array.MaxLength / 3 || nv > Array.MaxLength / 3))
            {
                rc = LimitExceeded;
            }

            if (rc != Ok)
            {
                xyz = [];
                triangles = [];
                return rc;
            }

            xyz = new float[(int)(nv * 3)];
            triangles = new int[(int)(nf * 3)];
            if (xyz.Length > 0)
            {
                new ReadOnlySpan<float>((void*)pv, xyz.Length).CopyTo(xyz);
            }

            if (triangles.Length > 0)
            {
                // 下标已在垫片中判过 < 顶点数；顶点数受 int 数组长度约束，转 int 不溢出。
                new ReadOnlySpan<int>((void*)pf, triangles.Length).CopyTo(triangles);
            }

            return rc;
        }
        finally
        {
            if (pv != IntPtr.Zero)
            {
                sndraco_free(pv);
            }

            if (pf != IntPtr.Zero)
            {
                sndraco_free(pf);
            }
        }
    }
}
