using System;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Mesh.Boolean;

/// <summary>
/// 原生 mcut 网格布尔（mcut 1.2.0，Lix deps_src 副本）经垫片 <c>snmcut</c> 调用。
/// 垫片函数体即原版 <c>do_boolean_single</c>〔Lix MeshBoolean.cpp〕；与原版的接口层差别见 <c>native/snmcut/snmcut.cpp</c> 文件头：
/// 源网格为空时的 UNION / B_NOT_A 捷径与 UNION 失败时的 <c>merge_mcut_meshes</c> 由调用方做。
/// 原生库缺失、架构不符或符号缺失时 <see cref="Available"/> 为 false。
/// </summary>
internal static partial class NativeMcut
{
    /// <summary>A − B〔原版 "A_NOT_B"〕。</summary>
    internal const int ANotB = 0;

    /// <summary>B − A〔原版 "B_NOT_A"〕。</summary>
    internal const int BNotA = 1;

    /// <summary>并〔原版 "UNION"〕。</summary>
    internal const int Union = 2;

    /// <summary>交〔原版 "INTERSECTION"〕。</summary>
    internal const int Intersection = 3;

    /// <summary>成功。</summary>
    internal const int Ok = 0;

    /// <summary>失败（原版返回 false）。</summary>
    internal const int Failed = 1;

    /// <summary>UNION 回落：原版调 <c>merge_mcut_meshes(src, cut)</c> 后返回 true，调用方把两网格直接合并〔MeshBoolean.cpp〕。</summary>
    internal const int UnionFallback = 2;

    private const string Library = "snmcut";

    private static readonly Lazy<bool> s_available = new(Probe);

    /// <summary>垫片版本串（与 build-native-mcut.sh 的 ABI 印记、Cli 的 SnMcutAbi 同一行）。</summary>
    internal const string Version = "snmcut 2: mcut 1.2.0";

    /// <summary>原生库可用（<c>snm_version</c> 为 <see cref="Version"/>）。进程内首次使用时探测一次。</summary>
    internal static bool Available => s_available.Value;

    private static bool Probe()
    {
        try
        {
            return Marshal.PtrToStringAnsi(snm_version()) == Version;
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
    private static unsafe partial int snm_boolean_single(
        int op,
        double* srcV,
        uint nSrcV,
        uint* srcF,
        uint nSrcF,
        double* cutV,
        uint nCutV,
        uint* cutF,
        uint nCutF,
        out IntPtr outV,
        out uint nOutV,
        out IntPtr outF,
        out uint nOutF);

    [LibraryImport(Library)]
    private static partial void snm_free(IntPtr buffer);

    [LibraryImport(Library)]
    private static unsafe partial int snm_seam_corefine(double* srcV, uint nSrcV, uint* srcF, uint nSrcF, double* cutV, uint nCutV, uint* cutF, uint nCutF, out IntPtr result);

    [LibraryImport(Library)]
    private static unsafe partial int snm_clip_fragments(double* srcV, uint nSrcV, uint* srcF, uint nSrcF, double* cutV, uint nCutV, uint* cutF, uint nCutF, out IntPtr result);

    [LibraryImport(Library)]
    private static partial int snm_result_field(IntPtr result, int field, out IntPtr data, out uint count);

    [LibraryImport(Library)]
    private static partial void snm_result_free(IntPtr result);

    [LibraryImport(Library)]
    private static partial IntPtr snm_version();

    /// <summary>
    /// 单次 mcut 布尔〔MeshBoolean.cpp <c>do_boolean_single</c>〕。
    /// 顶点为 x,y,z 平铺的 double，面为三角形下标三元组平铺。<paramref name="op"/> 取 <see cref="ANotB"/>、<see cref="BNotA"/>、<see cref="Union"/>、<see cref="Intersection"/>。
    /// 返回 <see cref="Ok"/> 时 <paramref name="outV"/> / <paramref name="outF"/> 为结果；其他返回值时两者为空数组。
    /// </summary>
    internal static unsafe int BooleanSingle(int op, double[] srcV, uint[] srcF, double[] cutV, uint[] cutF, out double[] outV, out uint[] outF)
    {
        ArgumentNullException.ThrowIfNull(srcV);
        ArgumentNullException.ThrowIfNull(srcF);
        ArgumentNullException.ThrowIfNull(cutV);
        ArgumentNullException.ThrowIfNull(cutF);

        int rc;
        IntPtr pv;
        IntPtr pf;
        uint nv;
        uint nf;
        fixed (double* sv = srcV)
        fixed (uint* sf = srcF)
        fixed (double* cv = cutV)
        fixed (uint* cf = cutF)
        {
            rc = snm_boolean_single(
                op,
                sv,
                (uint)(srcV.Length / 3),
                sf,
                (uint)(srcF.Length / 3),
                cv,
                (uint)(cutV.Length / 3),
                cf,
                (uint)(cutF.Length / 3),
                out pv,
                out nv,
                out pf,
                out nf);
        }

        try
        {
            if (rc != Ok)
            {
                outV = [];
                outF = [];
                return rc;
            }

            outV = new double[checked((int)nv * 3)];
            outF = new uint[checked((int)nf * 3)];
            if (outV.Length > 0)
            {
                new ReadOnlySpan<double>((void*)pv, outV.Length).CopyTo(outV);
            }

            if (outF.Length > 0)
            {
                new ReadOnlySpan<uint>((void*)pf, outF.Length).CopyTo(outF);
            }

            return rc;
        }
        finally
        {
            if (pv != IntPtr.Zero)
            {
                snm_free(pv);
            }

            if (pf != IntPtr.Zero)
            {
                snm_free(pf);
            }
        }
    }

    /// <summary>无接缝（不相交，或只有部分切割而 mcut 不给源网格接缝）。</summary>
    internal const int NoSeam = 3;

    /// <summary>
    /// mcut 输出的若干连通分量（snmcut 2 句柄结果的托管副本）。下标都已加上前序分量的顶点偏移；
    /// 映射表里 <see cref="Undefined"/> 表示交点或 mcut 分割多边形时新加的点。
    /// </summary>
    internal sealed class McutComponents
    {
        /// <summary>MC_UNDEFINED_VALUE。</summary>
        internal const uint Undefined = uint.MaxValue;

        public double[] Vertices { get; init; } = [];

        public uint[] VertexMap { get; init; } = [];

        public uint[] SeamVertices { get; init; } = [];

        public uint[] FaceSizes { get; init; } = [];

        public uint[] Faces { get; init; } = [];

        public uint[] FaceMap { get; init; } = [];

        public uint[] Triangles { get; init; } = [];

        public uint[] TriangleMap { get; init; } = [];

        public uint[] ComponentVertexCount { get; init; } = [];

        public uint[] ComponentTriangleCount { get; init; } = [];

        /// <summary>McFragmentLocation：1 ABOVE，2 BELOW，4 UNDEFINED；接缝为 0。</summary>
        public uint[] ComponentLocation { get; init; } = [];

        /// <summary>施加在切割网格上的平移（3 个分量）。</summary>
        public double[] Perturbation { get; init; } = [];
    }

    /// <summary>
    /// 源网格接缝：源网格加上沿与切割网格交线插入的边与点（mcut MC_DISPATCH_FILTER_SEAM_SRCMESH）。
    /// 先不扰动；一般位置不满足时把切割网格整体平移定序小向量再试（见垫片 SeamCorefine），所用平移在 <see cref="McutComponents.Perturbation"/>。
    /// 返回 <see cref="Ok"/>、<see cref="Failed"/> 或 <see cref="NoSeam"/>。
    /// </summary>
    internal static unsafe int SeamCorefine(double[] srcV, uint[] srcF, double[] cutV, uint[] cutF, out McutComponents result)
    {
        ArgumentNullException.ThrowIfNull(srcV);
        ArgumentNullException.ThrowIfNull(srcF);
        ArgumentNullException.ThrowIfNull(cutV);
        ArgumentNullException.ThrowIfNull(cutF);
        int rc;
        IntPtr handle;
        fixed (double* sv = srcV)
        fixed (uint* sf = srcF)
        fixed (double* cv = cutV)
        fixed (uint* cf = cutF)
        {
            rc = snm_seam_corefine(sv, (uint)(srcV.Length / 3), sf, (uint)(srcF.Length / 3), cv, (uint)(cutV.Length / 3), cf, (uint)(cutF.Length / 3), out handle);
        }

        result = Collect(rc, handle);
        return rc;
    }

    /// <summary>
    /// 源网格被切割网格分开的不封口碎片（SEALING_NONE；ABOVE / BELOW / UNDEFINED 都取），分派标志同 do_boolean_single
    /// （VERTEX_ARRAY_DOUBLE | ENFORCE_GENERAL_POSITION）。不相交时零个分量。返回 <see cref="Ok"/> 或 <see cref="Failed"/>。
    /// </summary>
    internal static unsafe int ClipFragments(double[] srcV, uint[] srcF, double[] cutV, uint[] cutF, out McutComponents result)
    {
        ArgumentNullException.ThrowIfNull(srcV);
        ArgumentNullException.ThrowIfNull(srcF);
        ArgumentNullException.ThrowIfNull(cutV);
        ArgumentNullException.ThrowIfNull(cutF);
        int rc;
        IntPtr handle;
        fixed (double* sv = srcV)
        fixed (uint* sf = srcF)
        fixed (double* cv = cutV)
        fixed (uint* cf = cutF)
        {
            rc = snm_clip_fragments(sv, (uint)(srcV.Length / 3), sf, (uint)(srcF.Length / 3), cv, (uint)(cutV.Length / 3), cf, (uint)(cutF.Length / 3), out handle);
        }

        result = Collect(rc, handle);
        return rc;
    }

    private static McutComponents Collect(int rc, IntPtr handle)
    {
        if (rc != Ok || handle == IntPtr.Zero)
        {
            return new McutComponents();
        }

        try
        {
            return new McutComponents
            {
                Vertices = Field<double>(handle, 0),
                VertexMap = Field<uint>(handle, 1),
                SeamVertices = Field<uint>(handle, 2),
                FaceSizes = Field<uint>(handle, 3),
                Faces = Field<uint>(handle, 4),
                FaceMap = Field<uint>(handle, 5),
                Triangles = Field<uint>(handle, 6),
                TriangleMap = Field<uint>(handle, 7),
                ComponentVertexCount = Field<uint>(handle, 8),
                ComponentTriangleCount = Field<uint>(handle, 9),
                ComponentLocation = Field<uint>(handle, 10),
                Perturbation = Field<double>(handle, 11),
            };
        }
        finally
        {
            snm_result_free(handle);
        }
    }

    private static unsafe T[] Field<T>(IntPtr handle, int field)
        where T : unmanaged
    {
        if (snm_result_field(handle, field, out IntPtr data, out uint count) != 0 || count == 0 || data == IntPtr.Zero)
        {
            return [];
        }

        var r = new T[checked((int)count)];
        new ReadOnlySpan<T>((void*)data, r.Length).CopyTo(r);
        return r;
    }
}
