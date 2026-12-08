using System.Collections.Generic;
using LibTessDotNet.Double;

namespace SlicerNet.Core.Mesh.Cut;

/// <summary>
/// 封口三角化：<c>triangulate_expolygons_3d</c> 的翻译〔Lix Tesselate.cpp <c>GluTessWrapper</c>〕。GLU 细分器换成 LibTessDotNet（Double 程序集）。
/// </summary>
/// <remarks>
/// 原版对 GLU 用默认设置：环绕规则 GLU_TESS_WINDING_ODD、法向自动计算；回调输出的 GL_TRIANGLES / FAN / STRIP 由包装器展开成三角形，flipped 时交换后两个顶点。与 GLU 的差异：
/// 1. GLU 的单轮廓快速路径〔glu-libtess render.c <c>__gl_renderCache</c>〕：只有一个非空轮廓且顶点数 ≤ TESS_MAX_CACHE(100) 时先尝试从首顶点扇形输出，不走扫描线。
///    LibTessDotNet 没有这一路径，三角剖分会不同，因此逐行翻译了该快速路径，失败时才交给 LibTessDotNet。
/// 2. 扫描线路径：三角形集合应一致，但每个三角形的起始顶点与 GLU 的 strip/fan 输出可能相差一个轮转，三角形次序也可能不同。
/// 3. 合并回调：原版 tessCombine 只取新顶点的 x、y，z 固定为 m_z；LibTessDotNet 输出顶点的 Position 即合并位置，结果相同；自交轮廓下新顶点坐标可能有末位差异。
/// 4. GLU 把超出 ±1e150 的坐标截断，这里不翻译（坐标为毫米量级）。
/// </remarks>
internal static class CapTessellator
{
    /// <summary>TESS_MAX_CACHE〔glu-libtess tess.h〕。</summary>
    private const int TessMaxCache = 100;

    /// <summary>render.c SIGN_INCONSISTENT。</summary>
    private const int SignInconsistent = 2;

    /// <summary>
    /// GluTessWrapper::tesselate3d(const ExPolygons&amp;, z, flipped)〔Lix Tesselate.cpp〕。
    /// 返回三角形顶点 xyz 平铺（每 9 个 double 一个三角形），z 恒为 <paramref name="z"/>。
    /// </summary>
    public static List<double> Triangulate(List<CutExPolygon> expolygons, double z, bool flipped)
    {
        var output = new List<double>();
        foreach (CutExPolygon expoly in expolygons)
        {
            // coords：unscale<double>(pt) = double(pt) * SCALING_FACTOR〔libslic3r.h〕，第三坐标 0。
            var contours = new List<double[]>(1 + expoly.Holes.Count) { Unscale(expoly.Contour) };
            foreach (List<CutPoint> hole in expoly.Holes)
            {
                contours.Add(Unscale(hole));
            }

            // gluTessBeginContour 在已有缓存顶点时置 emptyCache，下一个 gluTessVertex 建网格；缓存满 100 个也建网格。
            int nonEmpty = 0;
            int total = 0;
            foreach (double[] c in contours)
            {
                if (c.Length != 0)
                {
                    nonEmpty++;
                    total += c.Length / 2;
                }
            }

            if (nonEmpty <= 1 && total <= TessMaxCache)
            {
                double[] single = [];
                foreach (double[] c in contours)
                {
                    if (c.Length != 0)
                    {
                        single = c;
                    }
                }

                if (RenderCache(single, z, flipped, output))
                {
                    continue;
                }
            }

            Sweep(contours, z, flipped, output);
        }

        return output;
    }

    private static double[] Unscale(List<CutPoint> pts)
    {
        var xy = new double[pts.Count * 2];
        for (int i = 0; i < pts.Count; i++)
        {
            xy[2 * i] = (double)pts[i].X * CutLoops.ScalingFactor;
            xy[(2 * i) + 1] = (double)pts[i].Y * CutLoops.ScalingFactor;
        }

        return xy;
    }

    /// <summary>
    /// __gl_renderCache〔glu-libtess render.c〕：单轮廓扇形输出。返回 false 表示扇形朝向不一致，需走扫描线。
    /// 包装器对 GL_TRIANGLE_FAN / GL_TRIANGLES 的展开〔Tesselate.cpp〕一并在此完成。
    /// </summary>
    private static bool RenderCache(double[] xy, double z, bool flipped, List<double> output)
    {
        int n = xy.Length / 2;
        if (n < 3)
        {
            return true;
        }

        // tess->normal 为 0，按三角形和求法向〔render.c ComputeNormal，z 坐标恒 0〕。
        var norm = new double[3];
        ComputeNormal(xy, norm, check: false);
        int sign = ComputeNormal(xy, norm, check: true);
        if (sign == SignInconsistent)
        {
            return false;
        }

        if (sign == 0)
        {
            return true;
        }

        // GLU_TESS_WINDING_ODD：不过滤。n > 3 为 GL_TRIANGLE_FAN，否则 GL_TRIANGLES；两者在包装器里展开结果相同。
        int fanCount = n;
        int At(int k) => sign > 0 ? k : (k == 0 ? 0 : n - k);
        double p0x = xy[0];
        double p0y = xy[1];
        double p1x = xy[2 * At(1)];
        double p1y = xy[(2 * At(1)) + 1];
        for (int k = 2; k < fanCount; k++)
        {
            int v = At(k);
            double px = xy[2 * v];
            double py = xy[(2 * v) + 1];
            Emit(output, p0x, p0y, p1x, p1y, px, py, z, flipped);
            p1x = px;
            p1y = py;
        }

        return true;
    }

    /// <summary>ComputeNormal〔glu-libtess render.c〕（z 分量恒 0 仍按原式计算）。</summary>
    private static int ComputeNormal(double[] xy, double[] norm, bool check)
    {
        int n = xy.Length / 2;
        int sign = 0;
        if (!check)
        {
            norm[0] = norm[1] = norm[2] = 0.0;
        }

        double xc = xy[2] - xy[0];
        double yc = xy[3] - xy[1];
        double zc = 0.0 - 0.0;
        for (int k = 2; k < n; k++)
        {
            double xp = xc;
            double yp = yc;
            double zp = zc;
            xc = xy[2 * k] - xy[0];
            yc = xy[(2 * k) + 1] - xy[1];
            zc = 0.0 - 0.0;
            double n0 = (yp * zc) - (zp * yc);
            double n1 = (zp * xc) - (xp * zc);
            double n2 = (xp * yc) - (yp * xc);
            double dot = (n0 * norm[0]) + (n1 * norm[1]) + (n2 * norm[2]);
            if (!check)
            {
                if (dot >= 0)
                {
                    norm[0] += n0;
                    norm[1] += n1;
                    norm[2] += n2;
                }
                else
                {
                    norm[0] -= n0;
                    norm[1] -= n1;
                    norm[2] -= n2;
                }
            }
            else if (dot != 0)
            {
                if (dot > 0)
                {
                    if (sign < 0)
                    {
                        return SignInconsistent;
                    }

                    sign = 1;
                }
                else
                {
                    if (sign > 0)
                    {
                        return SignInconsistent;
                    }

                    sign = -1;
                }
            }
        }

        return sign;
    }

    /// <summary>扫描线路径：LibTessDotNet，奇偶规则、法向自动、输出三角形。</summary>
    private static void Sweep(List<double[]> contours, double z, bool flipped, List<double> output)
    {
        var tess = new Tess();
        foreach (double[] xy in contours)
        {
            var verts = new ContourVertex[xy.Length / 2];
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i].Position = new Vec3(xy[2 * i], xy[(2 * i) + 1], 0.0);
            }

            tess.AddContour(verts, ContourOrientation.Original);
        }

        tess.Tessellate(WindingRule.EvenOdd, ElementType.Polygons, 3);
        ContourVertex[] outVerts = tess.Vertices;
        int[] elems = tess.Elements;
        for (int e = 0; e < tess.ElementCount; e++)
        {
            int a = elems[3 * e];
            int b = elems[(3 * e) + 1];
            int c = elems[(3 * e) + 2];
            Emit(output, outVerts[a].Position.X, outVerts[a].Position.Y, outVerts[b].Position.X, outVerts[b].Position.Y,
                outVerts[c].Position.X, outVerts[c].Position.Y, z, flipped);
        }
    }

    /// <summary>tessVertex 的三角形输出〔Tesselate.cpp〕：pt0，然后 flip ? (ptr, pt1) : (pt1, ptr)。</summary>
    private static void Emit(List<double> output, double ax, double ay, double bx, double by, double cx, double cy, double z, bool flip)
    {
        output.Add(ax);
        output.Add(ay);
        output.Add(z);
        if (flip)
        {
            output.Add(cx);
            output.Add(cy);
            output.Add(z);
            output.Add(bx);
            output.Add(by);
            output.Add(z);
        }
        else
        {
            output.Add(bx);
            output.Add(by);
            output.Add(z);
            output.Add(cx);
            output.Add(cy);
            output.Add(z);
        }
    }
}
