using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Estimate;

/// <summary>加热器参数。</summary>
/// <param name="RateCPerS">升温速率 °C/s。</param>
/// <param name="LagS">每次开始升温前的滞后 s。</param>
/// <param name="MaxSimultaneous">同时升温的头数上限。</param>
/// <param name="AmbientC">文件开头的温度（室温 25 °C）。</param>
/// <param name="CoolRateCPerS">降温速率 °C/s；正无穷为瞬时降温（<see cref="Builtin"/>）。</param>
/// <param name="SettleDeltaC"><c>M109</c> 离目标不超过此值即视为到温；0 为到达目标。</param>
/// <param name="HeadRates">按物理头的升温速率；null 为 <paramref name="RateCPerS"/>（S7 表 <c>heaters.heads[]</c>）。</param>
/// <param name="HeadLags">按物理头的滞后；null 为 <paramref name="LagS"/>。</param>
/// <param name="HeadCools">按物理头的降温速率；null 为 <paramref name="CoolRateCPerS"/>。</param>
/// <param name="TailBandC">离目标此值以内按 <paramref name="TailTauS"/> 指数逼近（S7 表 <c>tail_band_c</c>）；0 为线性升到目标（下称"线性档"，即现行模型）。</param>
/// <param name="TailTauS">指数逼近的时间常数。</param>
/// <param name="SettleSlope">尾段档 <c>M109</c> 另要求 离目标 ÷ τ ≤ 此值。</param>
/// <param name="InactiveDeltaC">离目标不超过此值的头不占升温名额、不加滞后（<c>inactive_temp_delta_c</c>，两档都用）；0 为到温才让出名额（<see cref="Builtin"/>）。</param>
internal sealed record HeaterParams(double RateCPerS, double LagS, int MaxSimultaneous, double AmbientC,
    double CoolRateCPerS = double.PositiveInfinity, double SettleDeltaC = 0, IReadOnlyList<double>? HeadRates = null, IReadOnlyList<double>? HeadLags = null,
    IReadOnlyList<double>? HeadCools = null, double TailBandC = 0, double TailTauS = 2, double SettleSlope = 0.5, double InactiveDeltaC = 0)
{
    public static HeaterParams Builtin { get; } = new(4.69, 2, 2, 25);

    /// <summary>S7：表的 <c>heaters</c>；内置 v0 为线性降温 1 °C/s 到 max(目标, 室温)，离目标 ≤ 1.5 °C 即贴到目标，<c>M109</c> 离目标 ≤ 1.5 °C
    /// 即完成〔calibration_v0.json heaters〕。</summary>
    public static HeaterParams Of(TcoTimeTable t)
    {
        ArgumentNullException.ThrowIfNull(t);
        return new(t.HeatRate[0], t.HeatLag[0], t.MaxConcurrentHeating, 25, CoolRateCPerS: t.CoolRate[0], SettleDeltaC: t.SettleDelta,
            HeadRates: t.HeatRate, HeadLags: t.HeatLag, HeadCools: t.CoolRate, TailBandC: t.TailBand, TailTauS: t.TailTau, SettleSlope: t.SettleSlope,
            InactiveDeltaC: t.InactiveTempDelta);
    }

    /// <summary>尾段档（<see cref="TailBandC"/> &gt; 0）〔源码 Core RC1 TimeModel.cpp heat_step / heat_settled〕。</summary>
    public bool Tail => TailBandC > 0;

    public double Rate(int head) => HeadRates is { } r ? r[Math.Clamp(head, 0, r.Count - 1)] : RateCPerS;

    public double Lag(int head) => HeadLags is { } r ? r[Math.Clamp(head, 0, r.Count - 1)] : LagS;

    public double Cool(int head) => HeadCools is { } r ? r[Math.Clamp(head, 0, r.Count - 1)] : CoolRateCPerS;

    /// <summary>尾段档 <c>M109</c> 完成时离目标的上限：min(settle_delta, settle_slope × τ)。</summary>
    public double SettledGap => Math.Min(SettleDeltaC, SettleSlope * TailTauS);
}

/// <summary>
/// 每个物理头一个温度状态的等温模型。升温：滞后之后以恒定速率线性上升，封顶于目标，温度在查询时按公式求出；正在升温的头达到上限时新设定的头先进先出排队；
/// 降温没有数据，目标不高于当前温度时视为瞬时；正在升温的头被改设更高目标时从当前温度继续升、不再加滞后。
/// 尾段档（S7 表 <c>tail_band_c</c> &gt; 0）：升到离目标 <c>tail_band</c> 后按 e^(−t/τ) 逼近；离目标不超过 <c>inactive_temp_delta</c> 即让出名额（<see
/// cref="HeadState.Approach"/>），
/// 升温开始时已在其内的头不占名额、不加滞后〔源码 TimeModel.cpp〕。线性档的让出名额同尾段档；<see cref="HeaterParams.InactiveDeltaC"/> 为 0 时到温才让出。
/// </summary>
internal sealed class HeaterModel
{
    private readonly HeaterParams _p;
    private readonly Head[] _heads;
    private readonly List<int> _queue = [];

    public HeaterModel(int headCount, HeaterParams parameters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(headCount, 1);
        ArgumentNullException.ThrowIfNull(parameters);
        _p = parameters;
        _heads = new Head[headCount];
        for (int i = 0; i < headCount; i++)
        {
            _heads[i] = new Head { Base = parameters.AmbientC, Target = parameters.AmbientC, State = HeadState.Idle };
        }
    }

    public static string CoolingModel => "instant";

    public int HeadCount => _heads.Length;

    /// <summary>设定头 <paramref name="head"/> 的目标（<c>M104</c>/<c>M109</c>）。</summary>
    public void SetTarget(int head, double target, double now)
    {
        Advance(now);
        ref Head h = ref _heads[head];
        double temp = TemperatureAt(head, now);
        if (target <= temp)
        {
            bool wasHeating = h.State == HeadState.Heating;
            if (h.State == HeadState.Queued)
            {
                _queue.Remove(head);
            }

            double floor = Math.Max(target, _p.AmbientC);
            if (double.IsPositiveInfinity(_p.Cool(head)))
            {
                h = new Head { Base = target, Target = target, State = HeadState.Idle };    // 瞬时降温
            }
            else if (temp - floor <= _p.SettleDeltaC)
            {
                h = new Head { Base = floor, Target = target, State = HeadState.Idle };     // 离下限不超过 settle_delta：直接贴到下限
            }
            else
            {
                h = new Head { Base = temp, Target = target, Floor = floor, Start = now, State = HeadState.Cooling };
            }

            if (wasHeating && _queue.Count > 0)
            {
                int next = _queue[0];       // 升温中的头被改低（瞬时降温）即空出槽位，队首从此刻开始
                _queue.RemoveAt(0);
                StartHeating(next, now);
            }

            return;
        }

        if (h.State == HeadState.Heating)
        {
            h.Base = temp;
            h.Start = now;
            h.Lag = 0;
            h.Target = target;
            h.Reach = now + RiseTime(head, temp, target, _p.InactiveDeltaC);
            return;
        }

        if (target - temp <= _p.InactiveDeltaC)
        {
            if (h.State == HeadState.Queued)
            {
                _queue.Remove(head);   // 排队中的头改到 inactive_temp_delta 以内：不再要名额
            }

            h = new Head { Base = temp, Target = target, Start = now, State = HeadState.Approach };   // 不占名额、不加滞后
            return;
        }

        h.Base = temp;
        h.Target = target;
        if (h.State != HeadState.Queued)
        {
            if (ActiveCount() < _p.MaxSimultaneous)
            {
                StartHeating(head, now);
            }
            else
            {
                h.State = HeadState.Queued;
                _queue.Add(head);
            }
        }
    }

    /// <summary><c>M109</c>：返回从 <paramref name="now"/> 起等到该头到温的秒数（已到温为 0）。排队中的头先按队列推进到开始升温。</summary>
    public double WaitSeconds(int head, double now)
    {
        Advance(now);
        while (_heads[head].State == HeadState.Queued)
        {
            if (EarliestReach() is (_, double r) && (!double.IsFinite(r) || r > now + MaxWaitS))
            {
                return MaxWaitS;   // 占着名额的头 1 小时内到不了温（含速率 ≤ 0 永远到不了）：原版等满 1 小时放弃，不推进队列、头仍排队〔Core TimeModel.cpp〕
            }

            if (!ReleaseEarliest())
            {
                throw new InvalidOperationException("queued heater with no active heater to wait for");
            }
        }

        Head w = _heads[head];
        if (_p.Tail)
        {
            return Math.Min(MaxWaitS, TailWait(head, w, now));
        }

        if (_p.SettleDeltaC > 0 && w.Target > 0 && Math.Abs(w.Target - TemperatureAt(head, now)) <= _p.SettleDeltaC)
        {
            return 0;   // 已在 settle_delta 内：不等
        }

        double settleTerm = _p.Rate(head) > 0 ? Math.Min(_p.SettleDeltaC, w.Target - w.Base) / _p.Rate(head) : 0;   // 速率 ≤ 0 时升温段为无穷，不减
        double wait = w.State switch
        {
            HeadState.Heating => Math.Max(0, w.Start + w.Lag + RiseTime(head, w.Base, w.Target, 0) - settleTerm - now),
            HeadState.Approach => Math.Max(0, w.Start + RiseTime(head, w.Base, w.Target, 0) - settleTerm - now),
            HeadState.Cooling when w.Target > 0 => Math.Max(0, w.Start + Div(w.Base - w.Floor - _p.SettleDeltaC, _p.Cool(head)) - now),   // 降到离下限 settle_delta 内
            _ => 0,
        };
        return Math.Min(MaxWaitS, wait);
    }

    /// <summary>尾段档的 <c>M109</c>：等到 −settle_delta ≤ 目标 − 温度 ≤ <see cref="HeaterParams.SettledGap"/>〔源码 heat_settled〕；升温与逼近按同一曲线，降温照线性档。</summary>
    private double TailWait(int head, Head w, double now)
    {
        double gap = w.Target - TemperatureAt(head, now);
        if (w.Target <= 0 || (gap <= _p.SettledGap && gap >= -_p.SettleDeltaC))
        {
            return 0;
        }

        return w.State switch
        {
            HeadState.Heating => Math.Max(0, w.Start + w.Lag + RiseTime(head, w.Base, w.Target, _p.SettledGap) - now),
            HeadState.Approach => Math.Max(0, w.Start + RiseTime(head, w.Base, w.Target, _p.SettledGap) - now),
            HeadState.Cooling => Math.Max(0, w.Start + Div(w.Base - w.Floor - _p.SettleDeltaC, _p.Cool(head)) - now),
            _ => 0,
        };
    }

    /// <summary>从 <paramref name="from"/> 起（滞后之后）升到离 <paramref name="target"/> 只差 <paramref name="gap"/> 的时长：线性档 max(0, 目标 − gap − 起点)
    /// ÷ 速率；尾段档线性到 band，之后 τ·ln(起始差 ÷ gap)。</summary>
    private double RiseTime(int head, double from, double target, double gap)
    {
        double rate = _p.Rate(head);
        if (!_p.Tail)
        {
            return gap > 0 ? Div(Math.Max(0, target - gap - from), rate) : Div(target - from, rate);
        }

        double band = _p.TailBandC;
        gap = Math.Max(gap, MinGapC);
        if (gap >= band)
        {
            return Div(Math.Max(0, target - gap - from), rate);
        }

        double linear = Div(Math.Max(0, target - band - from), rate);
        double gap0 = Math.Min(band, target - from);
        return gap0 > gap ? linear + (_p.TailTauS * Math.Log(gap0 / gap)) : linear;
    }

    /// <summary>一次 <c>M109</c> 最多等的模拟时长：原版逐步模拟，等满 1 小时放弃〔Core TimeModel.cpp <c>wait</c>〕。</summary>
    private const double MaxWaitS = 3600;

    /// <summary>温差 ÷ 速率。速率 ≤ 0（表照 Core 收下）时原版逐步模拟升 / 降不动或反向：要走的温差为正即永远到不了（+∞，等待由 <see cref="MaxWaitS"/> 封顶），否则为 0。</summary>
    private static double Div(double x, double rate) => rate > 0 ? x / rate : x > 0 ? double.PositiveInfinity : 0;

    /// <summary>尾段档求时长时离目标的下限：表中 settle_delta 或 inactive_temp_delta 为 0 时指数逼近永不到达，按此值截止（原版等满 1 小时放弃）。</summary>
    private const double MinGapC = 1e-3;

    /// <summary>尾段档曲线：起点 <paramref name="from"/> 经 <paramref name="t"/> 秒（滞后之后）的温度。</summary>
    private double Curve(int head, double from, double target, double t)
    {
        if (t <= 0 || from >= target)
        {
            return from;
        }

        double band = _p.TailBandC;
        double linear = Div(Math.Max(0, target - band - from), _p.Rate(head));
        if (t <= linear)
        {
            return from + (_p.Rate(head) * t);
        }

        return target - (Math.Min(band, target - from) * Math.Exp(-(t - linear) / _p.TailTauS));
    }

    /// <summary>开打序列结束时：开打区内设定的目标视为已到温，不推进状态机、不计等温时间。</summary>
    public void AssumeReached(int head, double target)
    {
        if (_heads[head].State == HeadState.Queued)
        {
            _queue.Remove(head);
        }

        _heads[head] = new Head { Base = target, Target = target, State = HeadState.Idle };
    }

    public double TemperatureAt(int head, double t)
    {
        Head h = _heads[head];
        if (h.State == HeadState.Cooling)
        {
            double c = h.Base - (_p.Cool(head) * (t - h.Start));
            return c - h.Floor <= _p.SettleDeltaC ? h.Floor : c;
        }

        if (h.State == HeadState.Approach)
        {
            return Curve(head, h.Base, h.Target, t - h.Start);
        }

        if (h.State != HeadState.Heating)
        {
            return h.Base;
        }

        double rising = t - h.Start - h.Lag;
        if (_p.Tail)
        {
            return Curve(head, h.Base, h.Target, rising);
        }

        return rising <= 0 ? h.Base : Math.Min(h.Target, h.Base + (_p.Rate(head) * rising));
    }

    /// <summary>把到温时刻不晚于 <paramref name="now"/> 的头逐个结束，并按先进先出让队首在空出的时刻开始升温。</summary>
    private void Advance(double now)
    {
        while (EarliestReach() is (int head, double reach) && reach <= now)
        {
            Finish(head);
            if (_queue.Count > 0)
            {
                int next = _queue[0];
                _queue.RemoveAt(0);
                StartHeating(next, reach);
            }
        }
    }

    private bool ReleaseEarliest()
    {
        if (EarliestReach() is not (int head, double reach))
        {
            return false;
        }

        Finish(head);
        if (_queue.Count > 0)
        {
            int next = _queue[0];
            _queue.RemoveAt(0);
            StartHeating(next, reach);
        }

        return true;
    }

    private void Finish(int head)
    {
        ref Head h = ref _heads[head];
        if (_p.Tail || _p.InactiveDeltaC > 0)
        {
            double reach = h.Reach;
            h = new Head { Base = TemperatureAt(head, reach), Target = h.Target, Start = reach, State = HeadState.Approach };   // 让出名额，照同一曲线继续逼近
            return;
        }

        h = new Head { Base = h.Target, Target = h.Target, State = HeadState.Idle };
    }

    private void StartHeating(int head, double at)
    {
        ref Head h = ref _heads[head];
        h.State = HeadState.Heating;
        h.Start = at;
        h.Lag = _p.Lag(head);
        h.Reach = at + h.Lag + RiseTime(head, h.Base, h.Target, _p.InactiveDeltaC);
    }

    private int ActiveCount()
    {
        int n = 0;
        foreach (Head h in _heads)
        {
            if (h.State == HeadState.Heating)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>正在升温的头中到温最早的一个（同时刻取头号小者，确定）。</summary>
    private (int Head, double Reach)? EarliestReach()
    {
        (int, double)? best = null;
        for (int i = 0; i < _heads.Length; i++)
        {
            if (_heads[i].State == HeadState.Heating && (best is null || _heads[i].Reach < best.Value.Item2))
            {
                best = (i, _heads[i].Reach);
            }
        }

        return best;
    }

    private enum HeadState : byte
    {
        Idle,
        Heating,
        Queued,

        /// <summary>线性降温中（只在 <see cref="HeaterParams.CoolRateCPerS"/> 有限时）：温度 = max(下限, Base − 速率 ×（t − Start）)。</summary>
        Cooling,

        /// <summary>不占名额，自 Start 起从 Base 沿升温曲线逼近目标（不加滞后；线性档为恒速升到目标）。</summary>
        Approach,
    }

    private struct Head
    {
        public HeadState State;
        public double Base;
        public double Target;
        public double Start;
        public double Lag;
        public double Reach;
        public double Floor;
    }
}
