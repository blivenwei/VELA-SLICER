// Ported line by line from NLopt 2.5.0 (https://github.com/stevengj/nlopt, tag v2.5.0):
//   src/algs/neldermead/sbplx.c, src/algs/neldermead/nldrmd.c, src/algs/neldermead/neldermead.h,
//   src/util/redblack.c, src/util/stop.c
// The original files carry the following copyright and licence (MIT), which also applies to this derived file:
//
// Copyright (c) 2007-2014 Massachusetts Institute of Technology
//
// Permission is hereby granted, free of charge, to any person obtaining
// a copy of this software and associated documentation files (the
// "Software"), to deal in the Software without restriction, including
// without limitation the rights to use, copy, modify, merge, publish,
// distribute, sublicense, and/or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to
// the following conditions:
//
// The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
// LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
// OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
// WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using System;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>
/// NLopt 2.5.0 的 LN_SBPLX（Rowan 的 subplex，内层为带边界的 Nelder–Mead）逐行移植——原版 libnest2d 的 <c>opt::TOptimizer&lt;L_SUBPLEX&gt;</c> 即调用它
/// 〔Lix deps/NLopt 固定的 2.5.0：sbplx.c、nldrmd.c 等〕。只实现原版用到的停止条件：maxeval、ftol_rel / ftol_abs、xtol（恒为 0）、stopval（恒为 −∞）。
/// 单纯形的红黑树按 (f, 行号) 排序（原版以指针地址作次键，行在同一块内存中连续存放，等价于行号）。
/// </summary>
internal sealed class Subplex
{
    internal const int Failure = -1;
    internal const int InvalidArgs = -2;
    internal const int Success = 1;
    internal const int MinfMaxReached = 2;
    internal const int FtolReached = 3;
    internal const int XtolReached = 4;
    internal const int MaxevalReached = 5;

    private const double Psi = 0.25;
    private const double Omega = 0.1;
    private const int NsMin = 2;
    private const int NsMax = 5;

    private const double Alpha = 1;
    private const double Beta = 0.5;
    private const double Gamm = 2;
    private const double Delta = 0.5;

    private readonly int _maxEval;
    private readonly double _ftolRel;
    private readonly double _ftolAbs;
    private int _nevals;

    /// <param name="maxEval">最大求值次数（0 为不限）。</param>
    /// <param name="ftolRel">相对函数容差（libnest2d 的 relative_score_difference；NaN 视为未设，即 0）。</param>
    internal Subplex(int maxEval, double ftolRel)
    {
        _maxEval = maxEval;
        _ftolRel = double.IsNaN(ftolRel) ? 0 : ftolRel;
        _ftolAbs = 0;
    }

    /// <summary>
    /// 在盒约束 [lb, ub] 内最小化 f；<paramref name="x"/> 进为初值、出为最优点。返回 NLopt 结果码；<paramref name="minf"/> 为最优值。
    /// 初值越界时返回 <see cref="InvalidArgs"/>（原版 C++ 包装抛 invalid_argument）。
    /// </summary>
    internal int Optimize(Func<double[], double> f, double[] x, double[] lb, double[] ub, out double minf)
    {
        int n = x.Length;
        minf = double.PositiveInfinity;
        for (int i = 0; i < n; i++)
        {
            if (lb[i] > ub[i] || x[i] < lb[i] || x[i] > ub[i])
            {
                return InvalidArgs;
            }
        }

        _nevals = 0;
        var dx = new double[n];
        for (int i = 0; i < n; i++)
        {
            dx[i] = DefaultInitialStep(lb[i], ub[i], x[i]);
        }

        return Sbplx(n, f, lb, ub, x, ref minf, dx);
    }

    private static double DefaultInitialStep(double lb, double ub, double x)
    {
        double step = double.PositiveInfinity;
        if (!IsInf(ub) && !IsInf(lb) && (ub - lb) * 0.25 < step && ub > lb)
        {
            step = (ub - lb) * 0.25;
        }

        if (!IsInf(ub) && ub - x < step && ub > x)
        {
            step = (ub - x) * 0.75;
        }

        if (!IsInf(lb) && x - lb < step && x > lb)
        {
            step = (x - lb) * 0.75;
        }

        if (IsInf(step))
        {
            if (!IsInf(ub) && Math.Abs(ub - x) < Math.Abs(step))
            {
                step = (ub - x) * 1.1;
            }

            if (!IsInf(lb) && Math.Abs(x - lb) < Math.Abs(step))
            {
                step = (x - lb) * 1.1;
            }
        }

        if (IsInf(step) || IsTiny(step))
        {
            step = x;
        }

        if (IsInf(step) || step == 0.0)
        {
            step = 1;
        }

        return step;
    }

    private static bool IsInf(double x) => double.IsInfinity(x);

    private static bool IsTiny(double x) => x == 0.0 || double.IsSubnormal(x);

    private static bool RelStop(double vold, double vnew, double reltol, double abstol)
    {
        if (IsInf(vold))
        {
            return false;
        }

        return Math.Abs(vnew - vold) < abstol || Math.Abs(vnew - vold) < reltol * (Math.Abs(vnew) + Math.Abs(vold)) * 0.5 || (reltol > 0 && vnew == vold);
    }

    private bool StopFtol(double f, double oldf) => RelStop(oldf, f, _ftolRel, _ftolAbs);

    // xtol_rel = 0、xtol_abs = 0（libnest2d 未设）：relstop 只在 |Δ| < 0 时成立，恒假。
    private static bool StopX(ReadOnlySpan<double> x, ReadOnlySpan<double> oldx)
    {
        for (int i = 0; i < x.Length; i++)
        {
            if (!RelStop(oldx[i], x[i], 0, 0))
            {
                return false;
            }
        }

        return true;
    }

    private bool StopEvals() => _maxEval > 0 && _nevals >= _maxEval;

    private int Sbplx(int n, Func<double[], double> f, double[] lb, double[] ub, double[] x, ref double minf, double[] xstep0)
    {
        int ret;
        minf = f(x);
        ++_nevals;
        if (StopEvals())
        {
            return MaxevalReached;
        }

        var xstep = (double[])xstep0.Clone();
        var xprev = new double[n];
        var dx = new double[n];
        var p = new int[n];

        while (true)
        {
            double normi = 0;
            double normdx = 0;
            int ns;
            int nsubs = 0;
            double fdiffMax = 0;
            double fdiff;

            Array.Copy(x, xprev, n);

            // 下标按 |dx| 降序（原版 qsort_r，并列次序未指定；这里取稳定次序）。
            for (int i = 0; i < n; ++i)
            {
                p[i] = i;
            }

            for (int i = 1; i < n; i++)
            {
                int key = p[i];
                int j = i - 1;
                while (j >= 0 && Math.Abs(dx[p[j]]) < Math.Abs(dx[key]))
                {
                    p[j + 1] = p[j];
                    j--;
                }

                p[j + 1] = key;
            }

            for (int i = 0; i < n; ++i)
            {
                normdx += Math.Abs(dx[i]);
            }

            int ii;
            for (ii = 0; ii + NsMin < n; ii += ns)
            {
                int nk = ii + NsMax > n ? n : ii + NsMax;
                double nsGoodness = double.NegativeInfinity;
                double norm = normi;
                for (int k = ii; k < ii + NsMin - 1; ++k)
                {
                    norm += Math.Abs(dx[p[k]]);
                }

                ns = NsMin;
                for (int k = ii + NsMin - 1; k < nk; ++k)
                {
                    double goodness;
                    norm += Math.Abs(dx[p[k]]);
                    if (n - (k + 1) < NsMin)
                    {
                        continue;
                    }

                    goodness = k + 1 < n ? norm / (k + 1) - (normdx - norm) / (n - (k + 1)) : normdx / n;
                    if (goodness > nsGoodness)
                    {
                        nsGoodness = goodness;
                        ns = k + 1 - ii;
                    }
                }

                for (int k = ii; k < ii + ns; ++k)
                {
                    normi += Math.Abs(dx[p[k]]);
                }

                ++nsubs;
                ret = SubspaceStep(f, ii, ns, p, x, xstep, lb, ub, ref minf, out fdiff);
                if (fdiff > fdiffMax)
                {
                    fdiffMax = fdiff;
                }

                if (ret == Failure)
                {
                    return XtolReached;
                }

                if (ret != XtolReached)
                {
                    return ret;
                }
            }

            ns = n - ii;
            ++nsubs;
            ret = SubspaceStep(f, ii, ns, p, x, xstep, lb, ub, ref minf, out fdiff);
            if (fdiff > fdiffMax)
            {
                fdiffMax = fdiff;
            }

            if (ret == Failure)
            {
                return XtolReached;
            }

            if (ret != XtolReached)
            {
                return ret;
            }

            if (StopFtol(minf, minf + fdiffMax))
            {
                return FtolReached;
            }

            if (StopX(x, xprev))
            {
                int j;
                for (j = 0; j < n; ++j)
                {
                    if (Math.Abs(xstep[j]) * Psi > 0 && Math.Abs(xstep[j]) * Psi > 0 * Math.Abs(x[j]))
                    {
                        break;
                    }
                }

                if (j == n)
                {
                    return XtolReached;
                }
            }

            for (int i = 0; i < n; ++i)
            {
                dx[i] = x[i] - xprev[i];
            }

            double scale;
            if (nsubs == 1)
            {
                scale = Psi;
            }
            else
            {
                double stepnorm = 0;
                double dxnorm = 0;
                for (int i = 0; i < n; ++i)
                {
                    stepnorm += Math.Abs(xstep[i]);
                    dxnorm += Math.Abs(dx[i]);
                }

                scale = dxnorm / stepnorm;
                if (scale < Omega)
                {
                    scale = Omega;
                }

                if (scale > 1 / Omega)
                {
                    scale = 1 / Omega;
                }
            }

            for (int i = 0; i < n; ++i)
            {
                xstep[i] = dx[i] == 0 ? -(xstep[i] * scale) : Math.CopySign(xstep[i] * scale, dx[i]);
            }
        }
    }

    /// <summary>对下标 p[is..is+ns) 构成的子空间做一次 Nelder–Mead，结果写回 x（原版 subspace_func 求值时也把试探点写进 x）。</summary>
    private int SubspaceStep(Func<double[], double> f, int start, int ns, int[] p, double[] x, double[] xstep, double[] lb, double[] ub, ref double minf, out double fdiff)
    {
        var xsv = new double[ns];
        var stepv = new double[ns];
        var lbv = new double[ns];
        var ubv = new double[ns];
        for (int k = start; k < start + ns; ++k)
        {
            xsv[k - start] = x[p[k]];
            stepv[k - start] = xstep[p[k]];
            lbv[k - start] = lb[p[k]];
            ubv[k - start] = ub[p[k]];
        }

        double SubspaceFunc(double[] v)
        {
            for (int i = start; i < start + ns; ++i)
            {
                x[p[i]] = v[i - start];
            }

            return f(x);
        }

        int ret = Nldrmd(ns, SubspaceFunc, lbv, ubv, xsv, ref minf, stepv, Psi, out fdiff);
        for (int k = start; k < start + ns; ++k)
        {
            x[p[k]] = xsv[k - start];
        }

        return ret;
    }

    private static bool Close(double a, double b) => Math.Abs(a - b) <= 1e-13 * (Math.Abs(a) + Math.Abs(b));

    /// <summary>reflectpt：xnew = c + scale·(c − xold)，夹到边界；与 c 或 xold 重合时返回假。</summary>
    private static bool ReflectPt(int n, double[] xnew, double[] c, double scale, double[] xold, double[] lb, double[] ub)
    {
        bool equalc = true;
        bool equalold = true;
        for (int i = 0; i < n; ++i)
        {
            double newx = c[i] + scale * (c[i] - xold[i]);
            if (newx < lb[i])
            {
                newx = lb[i];
            }

            if (newx > ub[i])
            {
                newx = ub[i];
            }

            equalc = equalc && Close(newx, c[i]);
            equalold = equalold && Close(newx, xold[i]);
            xnew[i] = newx;
        }

        return !(equalc || equalold);
    }

    private static bool KeyLess(double[] fv, int a, int b) => fv[a] < fv[b] || (!(fv[a] > fv[b]) && a < b);

    /// <summary>nldrmd_minimize_（psi &gt; 0：以单纯形直径缩到初值的 psi 倍为收敛）。</summary>
    private int Nldrmd(int n, Func<double[], double> f, double[] lb, double[] ub, double[] x, ref double minf, double[] xstep, double psi, out double fdiff)
    {
        var fv = new double[n + 1];
        var px = new double[n + 1][];
        var c = new double[n];
        var xcur = new double[n];
        double ninv = 1.0 / n;
        int ret = Success;
        double initDiam = 0;
        double minfLocal = minf;

        fdiff = double.PositiveInfinity;
        px[0] = (double[])x.Clone();
        fv[0] = minfLocal;
        for (int i = 0; i < n; ++i)
        {
            double[] pt = (double[])x.Clone();
            px[i + 1] = pt;
            pt[i] += xstep[i];
            if (pt[i] > ub[i])
            {
                pt[i] = ub[i] - x[i] > Math.Abs(xstep[i]) * 0.1 ? ub[i] : x[i] - Math.Abs(xstep[i]);
            }

            if (pt[i] < lb[i])
            {
                if (x[i] - lb[i] > Math.Abs(xstep[i]) * 0.1)
                {
                    pt[i] = lb[i];
                }
                else
                {
                    pt[i] = x[i] + Math.Abs(xstep[i]);
                    if (pt[i] > ub[i])
                    {
                        pt[i] = 0.5 * ((ub[i] - x[i] > x[i] - lb[i] ? ub[i] : lb[i]) + x[i]);
                    }
                }
            }

            if (Close(pt[i], x[i]))
            {
                minf = minfLocal;
                return Failure;
            }

            fv[i + 1] = f(pt);
            if (CheckEval(pt, fv[i + 1], x, ref minfLocal, ref ret))
            {
                minf = minfLocal;
                return ret;
            }
        }

        while (true)
        {
            int low = 0;
            int high = 0;
            for (int i = 1; i <= n; i++)
            {
                if (KeyLess(fv, i, low))
                {
                    low = i;
                }

                if (KeyLess(fv, high, i))
                {
                    high = i;
                }
            }

            double fl = fv[low];
            double[] xl = px[low];
            double fh = fv[high];
            double[] xh = px[high];
            double fr;

            fdiff = fh - fl;

            if (initDiam == 0)
            {
                for (int i = 0; i < n; ++i)
                {
                    initDiam += Math.Abs(xl[i] - xh[i]);
                }
            }

            if (psi <= 0 && StopFtol(fl, fh))
            {
                ret = FtolReached;
                break;
            }

            Array.Clear(c);
            for (int i = 0; i < n + 1; ++i)
            {
                if (i != high)
                {
                    for (int j = 0; j < n; ++j)
                    {
                        c[j] += px[i][j];
                    }
                }
            }

            for (int i = 0; i < n; ++i)
            {
                c[i] *= ninv;
            }

            if (psi > 0)
            {
                double diam = 0;
                for (int i = 0; i < n; ++i)
                {
                    diam += Math.Abs(xl[i] - xh[i]);
                }

                if (diam < psi * initDiam)
                {
                    ret = XtolReached;
                    break;
                }
            }
            else
            {
                Array.Clear(xcur);
                for (int i = 0; i < n + 1; ++i)
                {
                    for (int j = 0; j < n; ++j)
                    {
                        double d = Math.Abs(px[i][j] - c[j]);
                        if (d > xcur[j])
                        {
                            xcur[j] = d;
                        }
                    }
                }

                for (int i = 0; i < n; ++i)
                {
                    xcur[i] += c[i];
                }

                if (StopX(c, xcur))
                {
                    ret = XtolReached;
                    break;
                }
            }

            if (!ReflectPt(n, xcur, c, Alpha, xh, lb, ub))
            {
                ret = XtolReached;
                break;
            }

            fr = f(xcur);
            if (CheckEval(xcur, fr, x, ref minfLocal, ref ret))
            {
                break;
            }

            if (fr < fl)
            {
                if (!ReflectPt(n, xh, c, Gamm, xh, lb, ub))
                {
                    ret = XtolReached;
                    break;
                }

                fh = f(xh);
                if (CheckEval(xh, fh, x, ref minfLocal, ref ret))
                {
                    break;
                }

                if (fh >= fr)
                {
                    fh = fr;
                    Array.Copy(xcur, xh, n);
                }
            }
            else if (fr < fv[Pred(fv, high, n)])
            {
                Array.Copy(xcur, xh, n);
                fh = fr;
            }
            else
            {
                if (!ReflectPt(n, xcur, c, fh <= fr ? -Beta : Beta, xh, lb, ub))
                {
                    ret = XtolReached;
                    break;
                }

                double fc = f(xcur);
                if (CheckEval(xcur, fc, x, ref minfLocal, ref ret))
                {
                    break;
                }

                if (fc < fr && fc < fh)
                {
                    Array.Copy(xcur, xh, n);
                    fh = fc;
                }
                else
                {
                    bool stop = false;
                    for (int i = 0; i < n + 1; ++i)
                    {
                        if (i != low)
                        {
                            if (!ReflectPt(n, px[i], xl, -Delta, px[i], lb, ub))
                            {
                                ret = XtolReached;
                                stop = true;
                                break;
                            }

                            fv[i] = f(px[i]);
                            if (CheckEval(px[i], fv[i], x, ref minfLocal, ref ret))
                            {
                                stop = true;
                                break;
                            }
                        }
                    }

                    if (stop)
                    {
                        break;
                    }

                    continue; // goto restart
                }
            }

            fv[high] = fh;
        }

        minf = minfLocal;
        return ret;
    }

    /// <summary>红黑树中 high 的前驱：除 high 外按 (f, 行号) 最大的行。</summary>
    private static int Pred(double[] fv, int high, int n)
    {
        int best = -1;
        for (int i = 0; i <= n; i++)
        {
            if (i == high)
            {
                continue;
            }

            if (best < 0 || KeyLess(fv, best, i))
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>CHECK_EVAL 宏；返回真表示须停止（ret 已设）。</summary>
    private bool CheckEval(double[] xc, double fc, double[] x, ref double minf, ref int ret)
    {
        ++_nevals;
        if (fc <= minf)
        {
            minf = fc;
            Array.Copy(xc, x, x.Length);
        }

        if (StopEvals())
        {
            ret = MaxevalReached;
            return true;
        }

        return false;
    }
}
