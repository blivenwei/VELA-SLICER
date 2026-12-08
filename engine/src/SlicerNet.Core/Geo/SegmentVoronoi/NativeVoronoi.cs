using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SlicerNet.Core.Geo.Region.Clipper;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>
/// 线段 Voronoi 的原生后端：垫片 <c>snclipper</c> 中的 Boost.Polygon 1.92.0 构造器加原版 <c>VoronoiDiagram</c> 的检出与旋转修复
/// （<c>sn_voronoi_repaired</c>；〔Lix 3bd21e04 Geometry/Voronoi.cpp〕），边、顶点、单元的次序与半边走向与原版相同。
/// 开关随原生 Clipper（<see cref="NativeClipper"/>，缺省开）；另可用环境变量 <c>SLICERNET_VORONOI_NATIVE=0</c> 单独关闭。
/// 垫片缺失、版本不符或返回异常码时走托管扫描（<see cref="SegmentVoronoiDiagram.BuildRepaired"/> 内的回退）。数据格式见 <c>native/snclipper/snvoronoi.cpp</c> 文件头。
/// </summary>
internal static partial class NativeVoronoi
{
    private const string Library = "snclipper";

    private const string Version = "boost.polygon 1.92.0+repair";

    private static readonly bool s_available = NativeClipper.Available && Environment.GetEnvironmentVariable("SLICERNET_VORONOI_NATIVE") != "0" && Probe();

    internal static bool Enabled => s_available;

    private static bool Probe()
    {
        try
        {
            return Marshal.PtrToStringAnsi(sn_voronoi_version()) == Version;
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

    [LibraryImport(Library)]
    private static unsafe partial int sn_voronoi_repaired(int* coords, int count, out IntPtr result, out int state, out int issue);

    [LibraryImport(Library)]
    private static partial void sn_free(IntPtr buffer);

    [LibraryImport(Library)]
    private static partial IntPtr sn_voronoi_version();

    /// <summary>构造并照原版检出、修复（结果的 <see cref="SegmentVoronoiDiagram.RepairState"/> / <see cref="SegmentVoronoiDiagram.Issue"/> 记原版的 State / IssueType）；
    /// 坐标超出 int32 或垫片返回异常码时返回 null（调用方走托管扫描）。
    /// <paramref name="frameOrigin"/>：原版物体坐标系原点在本引擎坐标中的位置。原版在物体坐标系（原点为包围盒中心）里构造，boost 的顶点与原版的
    /// 检出（double 取向、叉积）都随坐标量级变，故线段先减去它再交给垫片，顶点读回后加回（整数平移；单元的源坐标仍是本引擎坐标）。</summary>
    internal static unsafe SegmentVoronoiDiagram? TryBuild(IReadOnlyList<(Point2 A, Point2 B)> segments, Point2 frameOrigin)
    {
        int n = segments.Count;
        var coords = new int[4 * n];
        for (int i = 0; i < n; i++)
        {
            (Point2 a, Point2 b) = segments[i];
            a = new Point2(a.X - frameOrigin.X, a.Y - frameOrigin.Y);
            b = new Point2(b.X - frameOrigin.X, b.Y - frameOrigin.Y);
            if (a.X is < int.MinValue or > int.MaxValue || a.Y is < int.MinValue or > int.MaxValue
                || b.X is < int.MinValue or > int.MaxValue || b.Y is < int.MinValue or > int.MaxValue)
            {
                return null;
            }

            coords[4 * i] = (int)a.X;
            coords[(4 * i) + 1] = (int)a.Y;
            coords[(4 * i) + 2] = (int)b.X;
            coords[(4 * i) + 3] = (int)b.Y;
        }

        int rc;
        IntPtr result;
        int state;
        int issue;
        fixed (int* pc = coords)
        {
            rc = sn_voronoi_repaired(pc, n, out result, out state, out issue);
        }

        if (rc != 0 || result == IntPtr.Zero)
        {
            if (result != IntPtr.Zero)
            {
                sn_free(result);
            }

            return null;
        }

        try
        {
            long* o = (long*)result;
            int nv = (int)o[0];
            int ne = (int)o[1];
            int nc = (int)o[2];
            long k = 3;
            var vx = new double[nv];
            var vy = new double[nv];
            for (int i = 0; i < nv; i++)
            {
                vx[i] = BitConverter.Int64BitsToDouble(o[k++]) + frameOrigin.X;
                vy[i] = BitConverter.Int64BitsToDouble(o[k++]) + frameOrigin.Y;
            }

            int[] v0 = ReadInts(o, ref k, ne);
            int[] cell = ReadInts(o, ref k, ne);
            int[] next = ReadInts(o, ref k, ne);
            int[] prev = ReadInts(o, ref k, ne);
            var flags = new byte[ne / 2];
            for (int i = 0; i < flags.Length; i++)
            {
                flags[i] = (byte)o[k++];
            }

            int[] source = ReadInts(o, ref k, nc);
            var category = new VoronoiSourceCategory[nc];
            for (int i = 0; i < nc; i++)
            {
                category[i] = (VoronoiSourceCategory)(byte)o[k++];
            }

            int[] incident = ReadInts(o, ref k, nc);
            var copy = new (Point2 A, Point2 B)[n];
            for (int i = 0; i < n; i++)
            {
                copy[i] = segments[i];
            }

            SegmentVoronoiDiagram d = SegmentVoronoiDiagram.FromArrays(vx, vy, v0, cell, next, prev, flags, source, category, incident, copy);
            d.RepairState = (VoronoiRepairState)state;
            d.Issue = (VoronoiIssue)issue;
            d.IsBoostOrder = true;
            return d;
        }
        finally
        {
            sn_free(result);
        }
    }

    private static unsafe int[] ReadInts(long* o, ref long k, int count)
    {
        var a = new int[count];
        for (int i = 0; i < count; i++)
        {
            a[i] = (int)o[k++];
        }

        return a;
    }
}
