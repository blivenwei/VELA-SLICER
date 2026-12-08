using System;

namespace SlicerNet.Core.Estimate;

/// <summary>运动模型档位（<c>calibration.values_used</c> 的 <c>motion_model</c>）。</summary>
internal enum MotionModel : byte
{
    /// <summary>暂行档：t = d / v_cap，不计加减速、拐角、前瞻、ICV、最小巡航比。</summary>
    Simplified,

    /// <summary>两遍前瞻 + 梯形 / 三角形。</summary>
    Lookahead,
}

/// <summary>
/// 一条移动的规划输入：长度 d（只含 E 的移动取 |ΔE|）、单位方向、巡航上限 v_cap、加速度 a、
/// 虚拟加减速度 a_v（∞ 表示不施加最小巡航比）、挤出比 ρ = ΔE / d、是否带 XY 位移、是否只含 E。
/// </summary>
internal struct MoveSpec
{
    public double D;
    public double Ux;
    public double Uy;
    public double Uz;
    public double VCap;
    public double A;
    public double Av;
    public double Rho;
    public bool HasXy;
    public bool EOnly;
}

/// <summary>
/// 一个队列段的前瞻求解（段首尾速度为 0）：第一组前瞻用 a_v 在衔接上限约束下求平滑衔接速度 w，压低巡航上限；第二组用 a 求最终衔接速度；每条移动按梯形或三角形求时长。
/// 只用加减乘除与 √，不用三角函数与 <c>Math.Pow</c>；中间量先取 max(0, ·) 再开方。
/// </summary>
internal static class LookaheadPlanner
{
    public static void Solve(ReadOnlySpan<MoveSpec> moves, double scv, double icv, Span<double> seconds, Span<double> peaks)
    {
        int n = moves.Length;
        if (seconds.Length < n || peaks.Length < n)
        {
            throw new ArgumentException("output spans are shorter than the move list");
        }

        if (n == 0)
        {
            return;
        }

        // 衔接上限 J[i]：移动 i−1 与 i 之间（i = 1..n−1）；J[0] = J[n] = 0（段首尾）。
        var j = new double[n + 1];
        for (int i = 1; i < n; i++)
        {
            j[i] = Junction(in moves[i - 1], in moves[i], scv, icv);
        }

        // 第一组前瞻（a_v）：w 受 J 约束。
        var w = new double[n + 1];
        Array.Copy(j, w, n + 1);
        for (int i = n - 1; i >= 1; i--)
        {
            w[i] = Math.Min(w[i], Reach(w[i + 1], moves[i].Av, moves[i].D));
        }

        for (int i = 1; i < n; i++)
        {
            w[i] = Math.Min(w[i], Reach(w[i - 1], moves[i - 1].Av, moves[i - 1].D));
        }

        var cap = new double[n];
        for (int i = 0; i < n; i++)
        {
            double av = moves[i].Av;
            double cruise = double.IsPositiveInfinity(av) ? double.PositiveInfinity : Math.Sqrt(Math.Max(0, ((w[i] * w[i]) + (w[i + 1] * w[i + 1]) + (2 * av * moves[i].D)) / 2));
            cap[i] = Math.Min(moves[i].VCap, cruise);
        }

        // 第二组前瞻（a）。
        var v = new double[n + 1];
        for (int i = 1; i < n; i++)
        {
            v[i] = Math.Min(j[i], Math.Min(cap[i - 1], cap[i]));
        }

        for (int i = n - 1; i >= 1; i--)
        {
            v[i] = Math.Min(v[i], Reach(v[i + 1], moves[i].A, moves[i].D));
        }

        for (int i = 1; i < n; i++)
        {
            v[i] = Math.Min(v[i], Reach(v[i - 1], moves[i - 1].A, moves[i - 1].D));
        }

        for (int i = 0; i < n; i++)
        {
            (seconds[i], peaks[i]) = Profile(moves[i].D, v[i], v[i + 1], cap[i], moves[i].A);
        }
    }

    /// <summary>B 期简化档：t = d / v_cap，峰值 = v_cap。</summary>
    public static void SolveSimplified(ReadOnlySpan<MoveSpec> moves, Span<double> seconds, Span<double> peaks)
    {
        for (int i = 0; i < moves.Length; i++)
        {
            seconds[i] = moves[i].D / moves[i].VCap;
            peaks[i] = moves[i].VCap;
        }
    }

    /// <summary>衔接上限：拐角（向心近似，s = √((1 + cos φ)/2)）、两侧 v_cap、ICV（只用于两侧都带 XY 的移动）、纯挤出处为 0。</summary>
    internal static double Junction(in MoveSpec p, in MoveSpec q, double scv, double icv)
    {
        if (p.EOnly || q.EOnly)
        {
            return 0;
        }

        double limit = Math.Min(p.VCap, q.VCap);
        double cos = (p.Ux * q.Ux) + (p.Uy * q.Uy) + (p.Uz * q.Uz);
        double s = Math.Sqrt(Math.Max(0, (1 + cos) / 2));
        double oneMinus = 1 - s;
        if (oneMinus > 0)
        {
            double vj2 = scv * scv * (Math.Sqrt(2) - 1) * s / oneMinus;
            limit = Math.Min(limit, Math.Sqrt(Math.Max(0, vj2)));
        }

        if (p.HasXy && q.HasXy)
        {
            double dr = Math.Abs(p.Rho - q.Rho);
            if (dr > 0)
            {
                limit = Math.Min(limit, icv / dr);
            }
        }

        return limit;
    }

    /// <summary>从速度 <paramref name="v0"/> 以加速度 <paramref name="a"/> 走 <paramref name="d"/> 所能达到的速度：√(v0² + 2ad)。</summary>
    private static double Reach(double v0, double a, double d) =>
        double.IsPositiveInfinity(a) ? double.PositiveInfinity : Math.Sqrt(Math.Max(0, (v0 * v0) + (2 * a * d)));

    /// <summary>单条移动的时长与峰值：梯形，或距离不够时的三角形。</summary>
    internal static (double Seconds, double Peak) Profile(double d, double vs, double ve, double vc, double a)
    {
        double vs2 = vs * vs, ve2 = ve * ve, vc2 = vc * vc;
        double da = Math.Max(0, (vc2 - vs2) / (2 * a));
        double dd = Math.Max(0, (vc2 - ve2) / (2 * a));
        if (da + dd <= d)
        {
            double cruise = d - da - dd;
            return (((vc - vs) / a) + ((vc - ve) / a) + (cruise / vc), vc);
        }

        double vp = Math.Sqrt(Math.Max(0, ((2 * a * d) + vs2 + ve2) / 2));
        return ((Math.Max(0, vp - vs) / a) + (Math.Max(0, vp - ve) / a), vp);
    }
}
