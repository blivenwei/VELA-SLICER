using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 压力均衡之后的冷却：写出器开压力均衡时不预先降速，由压力均衡逐层输出之前照原版冷却缓冲计时、降速〔照 Lix GCode.cpp：压力均衡 → 冷却 → 风扇重排；
/// CoolingBuffer.cpp parse_layer_gcode、calculate_layer_slowdown〕。
/// </summary>
/// <param name="Settings">写出器设置（耗材冷却键、风扇键）。</param>
/// <param name="Spiral">输出层是否为螺旋花瓶启用层：只计对象挤出块（同写出器的估时口径）。</param>
/// <param name="Times">非 null 时按输出次序收集（输出层号，降速后的层时间 s）：第一遍写出交给正式写出求风扇。</param>
internal sealed record CoolingContext(WriterSettings Settings, Func<int, bool> Spiral, List<(int Layer, double TAfterS)>? Times);

internal sealed partial class PressureEqualizer
{
    private readonly CoolingContext? _cooling;
    private GcStream.LineList _streamLines;
    private List<ExtrusionBlock> _blocks = [];

    // 冷却缓冲的跨层状态〔照 Lix CoolingBuffer.cpp：current_pos 跨层保留〕：上一条带 E 行的 E 量（mm）；写出器所设速度与压力均衡输出的当前速度（mm/min），
    // 两者在改写段之后不同（块内其后不带 F 的行沿用段速度；块首与块外引擎运动恢复写出器所设值，同 Emitter.Raw）。
    private double _coolPrevE;
    private double _coolF;
    private double _coolOut;

    /// <summary>
    /// 一层的冷却：按改写后的行求估时项，由 <see cref="LayerCoolingPlan.Build"/> 求封顶与降速后的层时间，把封顶记到可降速块内各行（<see cref="PeLine.CapF"/>）。
    /// </summary>
    private void CoolLayer(int count, int outputLayer)
    {
        WriterSettings s = _cooling!.Settings;
        bool spiral = _cooling.Spiral(outputLayer);
        var terms = new List<LayerTimeTerm>();
        bool[] extruding = new bool[s.Filaments.Count];
        bool had = false;            // 本层已遇到第一条 ;_EXTRUDE_SET_SPEED（其前各行计 0）
        int lastSpeed = -1;          // 最近一条输出若是块内速度行，其估时项下标（无项时为 −2）；压力均衡改写时删去它〔照 Lix PressureEqualizer.cpp〕
        int speedBlock = -1;         // 已见过速度行的块
        for (int j = 0; j < count; j++)
        {
            PeLine p = _lines[j];
            int tool = _streamLines[p.Host].Tool.Value;
            bool adj = p.Block >= 0 && BlockAdjustable(p.Block, s);
            bool marker = p.Block < 0 || _blocks[p.Block].Joins; // 不参与冷却降速的块原版不带 ;_EXTRUDE_SET_SPEED（D-CFG-015 2.2）
            if (p.Modified)
            {
                if (lastSpeed != -1)
                {
                    if (lastSpeed >= 0)
                    {
                        terms.RemoveAt(lastSpeed);
                    }

                    lastSpeed = -1;
                }

                double len = p.DistXyz;
                double e = p.End[3] - p.Start[3];
                if (p.Pushes is { } pushes)
                {
                    float t0 = 0f;
                    foreach ((float t, float fRaw) in pushes)
                    {
                        float f = Quantize(fRaw);
                        AddSpeed(f, tool, adj, marker);
                        double part = Math.Min(1f, t) - t0;
                        AddMove(len * part, e * part, true, f, tool, true, adj);
                        t0 = Math.Min(1f, t);
                        _coolOut = f;
                    }
                }
                else
                {
                    AddSpeed(p.SingleF, tool, adj, marker);
                    AddMove(len, e, true, p.SingleF, tool, true, adj);
                    _coolOut = p.SingleF;
                }

                extruding[tool] = true;
                speedBlock = p.Block;
                lastSpeed = -1;
                continue;
            }

            if (p.Command is 0 or 1 && p.PureF)
            {
                _coolF = _coolOut = p.End[4];
                if (p.InBlock)
                {
                    AddSpeed(_coolF, tool, adj, marker); // 记下 lastSpeed：其后若是改写的行，原版压力均衡删去本行
                    speedBlock = p.Block;
                }
                else
                {
                    AddMove(0, 0, false, _coolF, tool, false, false); // 块外只有 F 的行：按上一条 E 计时（不可降速）
                    lastSpeed = -1;
                }

                continue;
            }

            lastSpeed = -1;
            if (p.Command is 0 or 1 && (p.Provided[0] || p.Provided[1] || p.Provided[2] || p.Provided[3]))
            {
                if (p.BlockStart && p.Block != speedBlock)
                {
                    // 写出器按自己的去重省去了块首速度行，原版此处有一条，按上一条 E 计时。
                    AddSpeed(_coolF, tool, adj, marker);
                    speedBlock = p.Block;
                }

                Modal(p);
                AddMove(p.DistXyz, p.End[3] - p.Start[3], p.Provided[3], _coolOut, tool, p.InBlock, adj);
                extruding[tool] |= p.Type == LineType.Extrude;
                lastSpeed = -1;
            }
            else if (p.Command is 2 or 3 && p.After < 0)
            {
                // 圆弧：本库不跟踪弧长，取写出器的简化估时折成长度。
                if (p.BlockStart && p.Block != speedBlock)
                {
                    AddSpeed(_coolF, tool, adj, marker); // 同直线行：写出器省去的块首速度行
                    speedBlock = p.Block;
                }

                Modal(p);
                double sec = _streamLines[p.Host].DurationUs / 1e6;
                Add(sec * _coolOut / 60.0, _coolOut, tool, p.InBlock, adj);
                if (p.Provided[3])
                {
                    _coolPrevE = Math.Abs(p.EUnits) / 1e5; // 圆弧的起止位置相同，E 取行内的量
                    extruding[tool] |= p.EUnits > 0;
                }

                lastSpeed = -1;
            }
            else if (p.Command == 4)
            {
                Add(Dwell(p.Raw), 60.0, tool, false, false); // 时间 = 长度 ÷ 1 mm/s
            }
        }

        LayerCoolingPlan plan = LayerCoolingPlan.Build(Math.Max(0, outputLayer), new LayerTimeTerms([.. terms], extruding), s);
        _cooling.Times?.Add((outputLayer, plan.TAfterS));
        for (int j = 0; j < count; j++)
        {
            PeLine p = _lines[j];
            p.CapF = p.Block >= 0 && BlockAdjustable(p.Block, s) ? plan.FeedCapMmPerMin(_streamLines[p.Host].Tool) : null;
        }

        // inObject：对象挤出块内的项（螺旋层只计这些）；capable：其中可降速的（不可降速的外墙块计为固定项）。
        void Add(double lengthMm, double feedMmPerMin, int tool, bool inObject, bool adjustable)
        {
            bool capable = inObject && adjustable;
            if (!had || lengthMm <= 0 || feedMmPerMin <= 0 || (spiral && !inObject))
            {
                return;
            }

            terms.Add(new LayerTimeTerm(lengthMm, feedMmPerMin / 60.0, capable ? LayerTimeKind.Capable : LayerTimeKind.Fixed, capable ? tool : -1, capable));
        }

        // 速度行（原版带 ;_EXTRUDE_SET_SPEED）：本层自此计时；按"只有 E 的移动"计，长度为上一条带 E 行的 E 量〔照 Lix CoolingBuffer.cpp〕。
        void AddSpeed(double f, int tool, bool capable, bool marker)
        {
            had |= marker;
            int before = terms.Count;
            Add(_coolPrevE, f, tool, true, capable);
            lastSpeed = terms.Count > before ? terms.Count - 1 : -2;
        }

        // 运动：有 XYZ 位移时按欧氏长度，否则按 E 量（行内没写 E 时沿用上一条带 E 行的量）〔照 Lix CoolingBuffer.cpp〕。
        void AddMove(double xyz, double e, bool hasE, double f, int tool, bool inObject, bool adjustable)
        {
            double eAmount = hasE ? Math.Abs(e) : _coolPrevE;
            Add(xyz > 0 ? xyz : eAmount, f, tool, inObject, adjustable);
            if (hasE)
            {
                _coolPrevE = Math.Abs(e);
            }
        }
    }

    /// <summary>运动行的当前速度：带 F 时两者都取它；不带 F 而压力均衡输出补写写出器所设值的行（块首、块外引擎运动，同 Emitter.NeedsFeed）恢复写出器所设值。</summary>
    private void Modal(PeLine p)
    {
        if (p.HasF)
        {
            _coolF = _coolOut = p.End[4];
        }
        else if (p.BlockStart || (!p.InBlock && p.Engine && !p.Extruding && p.Command is 0 or 1))
        {
            _coolOut = _coolF;
        }
    }

    /// <summary>块是否可降速：原版经 <c>_extrude</c> 写出的路径都可降速，<c>dont_slow_down_outer_wall</c> 时外墙除外〔照 Lix CoolingBuffer.cpp〕。</summary>
    private bool BlockAdjustable(int block, WriterSettings s)
    {
        ExtrusionBlock b = _blocks[block];
        return b.Joins && !(b.Role == RoleExternalPerimeter && s.Filament(_streamLines[b.Start].Tool).Cooling is { DontSlowDownOuterWall: true });
    }

    /// <summary><c>G4 S{秒}</c> / <c>G4 P{毫秒}</c> 的等待时间（s）〔照 Lix CoolingBuffer.cpp〕。</summary>
    private static double Dwell(byte[] raw)
    {
        string t = System.Text.Encoding.ASCII.GetString(raw);
        int semi = t.IndexOf(';', StringComparison.Ordinal);
        foreach (string w in (semi >= 0 ? t[..semi] : t).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (w.Length > 1 && (w[0] is 'S' or 'P') && double.TryParse(w.AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                return w[0] == 'S' ? v : v * 0.001;
            }
        }

        return 0;
    }
}
