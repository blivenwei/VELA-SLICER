using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Geo.Region.Clipper;

/// <summary>
/// Clipper1 兼容通道的原生后端：库对象的两种运算（逐条偏置、布尔执行）改由垫片 <c>snclipper</c> 中的 Clipper 6.4.2 C++ 版（构建时套自写补丁）执行；包装层的组合仍在 <see cref="Clipper1Ops"/>，两后端共用。
/// 开关同 Clipper2 原生后端（<see cref="NativeClipper"/>，缺省开，<c>SLICERNET_GEO_NATIVE=0</c> 关）；垫片里没有 Clipper1 部分（版本串不符）时只走托管后端，
/// 并由 <see cref="LoadFailed"/> 记入 <c>report.json</c> 与 <c>build_info.json</c> 的 <c>geo_native</c> 提示。
/// 垫片返回异常码时抛 <see cref="C1.ClipperException"/>，与托管库抛异常同样由通道退回现有内核并告警（W-SUP-002）。
/// 数据格式见 <c>native/snclipper/snclipper1.cpp</c> 文件头。
/// </summary>
internal static partial class NativeClipper1
{
    private const string Library = "snclipper";

    private const string Version = "6.4.2+sn1";

    private static readonly bool s_available = NativeClipper.Available && Probe();

    [ThreadStatic]
    private static long[]? t_subject;

    [ThreadStatic]
    private static long[]? t_clip;

    /// <summary>开关打开且垫片含 Clipper1 部分。</summary>
    internal static bool Enabled => s_available;

    internal static bool LoadFailed => NativeClipper.Available && !s_available;

    private static bool Probe()
    {
        try
        {
            return Marshal.PtrToStringAnsi(sn1_version()) == Version && HasExports();
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    // 动态加载时（JIT、以 SlicerNet.Core 为库引用的程序）另核对各运算入口都在，免得版本串对而缺入口时在运算中抛出（退出码 70）。
    // NativeAOT 静态链接（DirectPInvoke）时库不能按名加载，缺入口在链接时就失败，这里视为齐全。
    private static bool HasExports()
    {
        if (!NativeLibrary.TryLoad(Library, typeof(NativeClipper1).Assembly, null, out IntPtr handle))
        {
            return true;
        }

        return NativeLibrary.TryGetExport(handle, "sn1_offset", out _)
            && NativeLibrary.TryGetExport(handle, "sn1_execute", out _)
            && NativeLibrary.TryGetExport(handle, "sn_free", out _);
    }

    [LibraryImport(Library)]
    private static unsafe partial int sn1_offset(int joinType, int endType, int orientByPath, double delta, double limit, double shortestEdge, long* subject, out IntPtr result);

    [LibraryImport(Library)]
    private static unsafe partial int sn1_execute(int clipType, int subjectFill, int clipFill, int flags, long* subject, long* clip, int wantTree, out IntPtr result);

    [LibraryImport(Library)]
    private static partial void sn_free(IntPtr buffer);

    [LibraryImport(Library)]
    private static partial IntPtr sn1_version();

    /// <summary>逐条偏置（每条路径一个偏置对象，结果按输入次序拼接）。<paramref name="orientByPath"/> 时闭合多边形按本条方向取偏置量的符号并把顺时针条的结果反向（同 <see
    /// cref="Clipper1Ops.RawOffset"/>）。</summary>
    internal static unsafe List<List<C1.IntPoint>> Offset(List<List<C1.IntPoint>> paths, C1.JoinType join, C1.EndType end, bool orientByPath, double delta, double limit, double shortestEdge)
    {
        long[] s = Encode(ref t_subject, paths);
        int rc;
        IntPtr result;
        fixed (long* ps = s)
        {
            rc = sn1_offset((int)join, (int)end, orientByPath ? 1 : 0, delta, limit, shortestEdge, ps, out result);
        }

        return DecodePaths(rc, result);
    }

    internal static unsafe List<List<C1.IntPoint>> Execute(C1.ClipType op, C1.PolyFillType subjectFill, C1.PolyFillType clipFill, bool strictlySimple, bool reverse,
        List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>>? clip)
    {
        IntPtr result = Run(op, subjectFill, clipFill, strictlySimple, reverse, subject, clip, false, out int rc);
        return DecodePaths(rc, result);
    }

    /// <summary>布尔执行一次取孔洞树，直接转成带孔多边形：与 <see cref="Clipper1Ops.FromTree"/> 同一顺序（外轮廓按前序，孔为其子节点、保持先后，孔下的外轮廓递归在后）。</summary>
    internal static unsafe PolygonSet ExecuteToPolygons(C1.ClipType op, C1.PolyFillType fill, List<List<C1.IntPoint>> subject)
    {
        IntPtr result = Run(op, fill, fill, false, false, subject, null, true, out int rc);
        Check(rc, result);
        try
        {
            long* a = (long*)result;
            long count = a[1];
            long k = 2;
            var polygons = new List<Polygon>();
            var outers = new List<(Point2[] Ring, List<Point2[]> Holes)>();

            // 偶数深度为外轮廓、奇数深度为孔；孔挂在最近一个深度小一层的外轮廓下。外轮廓在前序首次遇到时占位，与 FromTree 的递归次序相同。
            var outerAtDepth = new List<int>();
            for (long i = 0; i < count; i++)
            {
                int depth = (int)a[k++];
                long n = a[k++];
                var ring = new Point2[n];
                for (long j = 0; j < n; j++)
                {
                    ring[j] = new Point2(a[k], a[k + 1]);
                    k += 2;
                }

                if (depth % 2 == 0)
                {
                    int at = outers.Count;
                    outers.Add((ring, []));
                    int level = depth / 2;
                    if (outerAtDepth.Count > level)
                    {
                        outerAtDepth[level] = at;
                    }
                    else
                    {
                        outerAtDepth.Add(at);
                    }
                }
                else
                {
                    outers[outerAtDepth[depth / 2]].Holes.Add(ring);
                }
            }

            foreach ((Point2[] ring, List<Point2[]> holes) in outers)
            {
                polygons.Add(Polygon.CreateTrusted(ring, [.. holes]));
            }

            return polygons.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateTrusted([.. polygons], null);
        }
        finally
        {
            sn_free(result);
        }
    }

    private static unsafe IntPtr Run(C1.ClipType op, C1.PolyFillType subjectFill, C1.PolyFillType clipFill, bool strictlySimple, bool reverse,
        List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>>? clip, bool wantTree, out int rc)
    {
        long[] s = Encode(ref t_subject, subject);
        long[]? c = clip is null ? null : Encode(ref t_clip, clip);
        int flags = (strictlySimple ? 1 : 0) | (reverse ? 2 : 0);
        IntPtr result;
        fixed (long* ps = s)
        fixed (long* pc = c)
        {
            rc = sn1_execute((int)op, (int)subjectFill, (int)clipFill, flags, ps, pc, wantTree ? 1 : 0, out result);
        }

        return result;
    }

    private static unsafe List<List<C1.IntPoint>> DecodePaths(int rc, IntPtr result)
    {
        Check(rc, result);
        try
        {
            long* a = (long*)result;
            long count = a[1];
            long k = 2;
            var paths = new List<List<C1.IntPoint>>((int)count);
            for (long i = 0; i < count; i++)
            {
                long n = a[k++];
                var p = new List<C1.IntPoint>((int)n);
                for (long j = 0; j < n; j++)
                {
                    p.Add(new C1.IntPoint(a[k], a[k + 1]));
                    k += 2;
                }

                paths.Add(p);
            }

            return paths;
        }
        finally
        {
            sn_free(result);
        }
    }

    private static void Check(int rc, IntPtr result)
    {
        if (rc != 0)
        {
            if (result != IntPtr.Zero)
            {
                sn_free(result);
            }

            throw new C1.ClipperException("native Clipper1 failure");
        }
    }

    /// <summary>编码进本线程的缓冲（[路径数, 点数, x, y, …]），只增不减、复用。</summary>
    private static long[] Encode(ref long[]? buffer, List<List<C1.IntPoint>> paths)
    {
        long need = 1;
        foreach (List<C1.IntPoint> p in paths)
        {
            need += 1 + (2L * p.Count);
        }

        long[] b = buffer ?? [];
        if (b.Length < need)
        {
            b = new long[Math.Max(need, b.Length * 2)];
            buffer = b;
        }

        b[0] = paths.Count;
        long k = 1;
        foreach (List<C1.IntPoint> p in paths)
        {
            b[k++] = p.Count;
            foreach (C1.IntPoint q in p)
            {
                b[k++] = q.X;
                b[k++] = q.Y;
            }
        }

        return b;
    }
}
